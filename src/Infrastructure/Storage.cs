using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Infrastructure;

public interface IProtector { byte[] Protect(byte[] plain); byte[] Unprotect(byte[] cipher); }
public sealed class WindowsProtector : IProtector
{
    public byte[] Protect(byte[] plain) => OperatingSystem.IsWindows() ? ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException("DPAPI requires Windows.");
    public byte[] Unprotect(byte[] cipher) => OperatingSystem.IsWindows() ? ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser) : throw new PlatformNotSupportedException("DPAPI requires Windows.");
}

public sealed record StartupSettings(AppSettings Settings, Credentials Credentials, string? Warning);

public sealed class SettingsStore(string folder, IProtector protector)
{
    private readonly object saveSync = new();
    private string FilePath(string name) => Path.Combine(folder, name);
    public AppSettings Load()
    {
        Directory.CreateDirectory(folder);
        string path = FilePath("settings.json");
        if (!File.Exists(path)) return new();
        byte[] raw = File.ReadAllBytes(path);
        var loaded = JsonSerializer.Deserialize<AppSettings>(raw, JsonCodec.Options)
            ?? throw new InvalidDataException("设置文件未包含有效配置。");
        int schema = HasExplicitSchemaVersion(raw) ? loaded.SchemaVersion : 0;
        if (schema < 3) loaded = loaded with { SchemaVersion = 3, Hotkey = "RightCtrl" };
        if (schema < 4) loaded = loaded with { SchemaVersion = 4, MaxHoldSeconds = loaded.MaxHoldSeconds == 120 ? 600 : loaded.MaxHoldSeconds, SilenceMs = loaded.SilenceMs == 800 ? 2500 : loaded.SilenceMs };
        if (schema < 5)
            loaded = loaded with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                SmartPunctuationEnabled = false,
                PolishEnabled = false,
                PreferFastDelivery = false
            };
        return loaded with { PolishPrompt = PolishRules.ResolvePrompt(loaded.PolishPrompt) };
    }
    private static bool HasExplicitSchemaVersion(byte[] utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in doc.RootElement.EnumerateObject())
            if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Number)
                return true;
        return false;
    }
    public Credentials LoadCredentials()
    {
        if (!File.Exists(FilePath("credentials.dat"))) return new();
        var credentials = JsonSerializer.Deserialize<Credentials>(protector.Unprotect(File.ReadAllBytes(FilePath("credentials.dat"))), JsonCodec.Options)
            ?? throw new InvalidDataException("凭据文件未包含有效 API Key。");
        if (credentials.BailianKey == null || credentials.DeepSeekKey == null ||
            credentials.BailianKey.Any(char.IsControl) || credentials.DeepSeekKey.Any(char.IsControl))
            throw new InvalidDataException("凭据文件中的 API Key 格式无效。");
        return credentials;
    }

    public StartupSettings LoadForStartup()
    {
        AppSettings settings;
        Credentials credentials;
        bool settingsFailed = false;
        var warnings = new List<string>();
        try
        {
            settings = Load();
            if (settings.WorkspaceId == null || settings.DeviceId == null || settings.ProjectId == null)
                throw new InvalidDataException("设置文件包含空的配置字段。");
            settings.Validate();
        }
        catch (Exception e) when (RecoverableLoadFailure(e))
        {
            settingsFailed = true;
            // An unreadable configuration cannot establish prior consent. Keep
            // history readable without saving, learning, deleting or inserting
            // new text automatically until the user reviews these settings.
            settings = new AppSettings
            {
                SaveMemory = false, AllowLearning = false, LearnCorrections = false,
                UseLexicon = false, DynamicLexicon = false, AutoExtract = false, AsrContext = false,
                PreviousContext = false, PolishEnabled = false, DictationOnly = true,
                RetentionDays = null
            };
            warnings.Add("设置文件无法读取，已临时关闭正文保存、学习和自动输入，并暂停自动清理历史。请检查设置后保存；原设置文件未改动。");
        }
        try { credentials = LoadCredentials(); }
        catch (Exception e) when (RecoverableLoadFailure(e))
        {
            credentials = new();
            warnings.Add("API Key 无法读取，请在设置中重新填写并保存。" + (settingsFailed ? "" : "原有偏好设置已保留。"));
        }
        return new(settings, credentials, warnings.Count == 0 ? null : string.Join("\n", warnings));
    }

    private static bool RecoverableLoadFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        System.Security.SecurityException or CryptographicException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;
    public void Save(AppSettings settings, Credentials credentials)
    {
        lock(saveSync)
        {
        settings.Validate(); Directory.CreateDirectory(folder);
        Atomic(FilePath("credentials.dat"), protector.Protect(JsonSerializer.SerializeToUtf8Bytes(credentials, JsonCodec.Options)));
        Atomic(FilePath("settings.json"), JsonSerializer.SerializeToUtf8Bytes(settings, JsonCodec.Options));
        }
    }
    public static void Atomic(string path, byte[] bytes)
    {
        string temp = path + ".new";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
        File.Move(temp, path, true);
    }
}

public record MemoryHit(SessionData Session, string Snippet, int SegmentCount);
public sealed partial class MemoryRepository : IAsyncDisposable
{
    private record Work(Action<SqliteConnection> Run, TaskCompletionSource Done, bool Initialize);
    private readonly string path;
    private readonly IProtector protector;
    private readonly Channel<Work> writes = Channel.CreateBounded<Work>(new BoundedChannelOptions(1000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task writer;
    private int queued;
    private int initialized;
    public bool IsAvailable => Volatile.Read(ref initialized) == 1;
    public int Queued => Volatile.Read(ref queued);
    public MemoryRepository(string path, IProtector protector)
    {
        this.path = path; this.protector = protector;
        writer = Task.Run(WriteLoop);
    }
    private SqliteConnection Open(bool initializing = false)
    {
        if (!initializing && !IsAvailable) throw new InvalidOperationException("本地记忆尚未成功初始化，已暂停数据库读写；听写结果仍可复制。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 3, Pooling = true }.ToString());
        try
        {
            c.Open();
            using var pragma = c.CreateCommand(); pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=3000; PRAGMA secure_delete=ON;"; pragma.ExecuteNonQuery(); return c;
        }
        catch { c.Dispose(); throw; }
    }
    private static bool IsTransientBusy(Exception e) => e is SqliteException se && se.SqliteErrorCode is 5 or 6;
    private static T RunWithBusyRetry<T>(Func<T> action)
    {
        int[] delays = [40, 120, 280];
        for (int attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (Exception e) when (attempt < delays.Length && IsTransientBusy(e)) { Thread.Sleep(delays[attempt]); }
        }
    }
    public Task InitializeAsync() => WriteAsync(c =>
    {
        using var version = c.CreateCommand(); version.CommandText = "PRAGMA user_version"; int value = Convert.ToInt32(version.ExecuteScalar());
        if (value > 3) throw new InvalidOperationException("数据库来自较新版本，请使用新版程序，原数据已保留。");
        using var command = c.CreateCommand(); command.CommandText = """
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY, project TEXT NOT NULL, created TEXT NOT NULL, revision INTEGER NOT NULL, payload BLOB NOT NULL);
CREATE INDEX IF NOT EXISTS sessions_project_date ON sessions(project,created);
CREATE TABLE IF NOT EXISTS segments(id TEXT PRIMARY KEY, session TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE, task TEXT NOT NULL, task_order INTEGER NOT NULL, sentence INTEGER NOT NULL, revision INTEGER NOT NULL, payload BLOB NOT NULL, UNIQUE(task,sentence));
CREATE INDEX IF NOT EXISTS segments_session ON segments(session,task_order,sentence);
CREATE TABLE IF NOT EXISTS terms(id TEXT PRIMARY KEY, scope TEXT NOT NULL, revision INTEGER NOT NULL, payload BLOB NOT NULL);
CREATE INDEX IF NOT EXISTS terms_scope ON terms(scope);
CREATE TABLE IF NOT EXISTS domain_profiles(project TEXT PRIMARY KEY,payload BLOB NOT NULL);
CREATE TABLE IF NOT EXISTS habit_profiles(project TEXT PRIMARY KEY,payload BLOB NOT NULL);
CREATE TABLE IF NOT EXISTS projects(id TEXT PRIMARY KEY, revision INTEGER NOT NULL, payload BLOB NOT NULL);
CREATE TABLE IF NOT EXISTS tombstones(kind TEXT NOT NULL,id TEXT NOT NULL, PRIMARY KEY(kind,id));
CREATE TABLE IF NOT EXISTS suppression(id TEXT PRIMARY KEY, scope TEXT NOT NULL,payload BLOB NOT NULL);
CREATE TABLE IF NOT EXISTS usage(id INTEGER PRIMARY KEY AUTOINCREMENT,day TEXT NOT NULL,purpose TEXT NOT NULL,input INTEGER NOT NULL,output INTEGER NOT NULL,unknown INTEGER NOT NULL,audio REAL NOT NULL);
CREATE TABLE IF NOT EXISTS corrections(id TEXT PRIMARY KEY,project TEXT NOT NULL,revision INTEGER NOT NULL,payload BLOB NOT NULL);
CREATE INDEX IF NOT EXISTS corrections_project ON corrections(project);
CREATE TABLE IF NOT EXISTS correction_sources(candidate TEXT NOT NULL REFERENCES corrections(id) ON DELETE CASCADE,segment TEXT NOT NULL REFERENCES segments(id) ON DELETE CASCADE,session TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,created TEXT NOT NULL,payload BLOB NOT NULL,PRIMARY KEY(candidate,segment));
CREATE INDEX IF NOT EXISTS correction_sources_segment ON correction_sources(segment);
CREATE INDEX IF NOT EXISTS correction_sources_session ON correction_sources(session);
CREATE TABLE IF NOT EXISTS correction_decisions(id TEXT PRIMARY KEY REFERENCES corrections(id) ON DELETE CASCADE);
CREATE TABLE IF NOT EXISTS term_observations(term TEXT NOT NULL REFERENCES terms(id) ON DELETE CASCADE,segment TEXT NOT NULL REFERENCES segments(id) ON DELETE CASCADE,session TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,project TEXT NOT NULL,corrected INTEGER NOT NULL CHECK(corrected IN (0,1)),created TEXT NOT NULL,corrected_at TEXT,PRIMARY KEY(term,segment));
CREATE INDEX IF NOT EXISTS term_observations_project ON term_observations(project,term,session);
CREATE INDEX IF NOT EXISTS term_observations_segment ON term_observations(segment);
CREATE INDEX IF NOT EXISTS term_observations_session ON term_observations(session);
CREATE TABLE IF NOT EXISTS term_stats_archive(project TEXT NOT NULL,term TEXT NOT NULL REFERENCES terms(id) ON DELETE CASCADE,uses INTEGER NOT NULL,corrections INTEGER NOT NULL,usage_score REAL NOT NULL,correction_score REAL NOT NULL,last_used TEXT,last_corrected TEXT,PRIMARY KEY(project,term));
PRAGMA user_version=3;
"""; command.ExecuteNonQuery();
        MergeDuplicateTerms(c);
        Volatile.Write(ref initialized, 1);
    }, initialize: true);
    private byte[] Pack<T>(T value) => protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value, JsonCodec.Options));
    private T Unpack<T>(byte[] value) => JsonSerializer.Deserialize<T>(protector.Unprotect(value), JsonCodec.Options)!;
    private static SqliteCommand Command(SqliteConnection c, string sql, params (string Key, object? Value)[] args)
    {
        var command = c.CreateCommand(); command.CommandText = sql;
        foreach (var (key,value) in args) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }
    private async Task WriteLoop()
    {
        await foreach (var work in writes.Reader.ReadAllAsync())
        {
            try
            {
                RunWithBusyRetry(() =>
                {
                    using var connection = Open(work.Initialize);
                    work.Run(connection);
                    return true;
                });
                work.Done.TrySetResult();
            }
            catch (Exception e) { if (work.Initialize) Volatile.Write(ref initialized, -1); work.Done.TrySetException(e); }
            finally { Interlocked.Decrement(ref queued); }
        }
    }
    private async Task WriteAsync(Action<SqliteConnection> work, bool initialize = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); Interlocked.Increment(ref queued);
        try { await writes.Writer.WriteAsync(new(work, done, initialize)); } catch { Interlocked.Decrement(ref queued); throw; }
        await done.Task;
    }
    public Task BarrierAsync() => WriteAsync(_ => { });
    private static bool Dead(SqliteConnection c, string kind, string id) { using var cmd = Command(c, "SELECT 1 FROM tombstones WHERE kind=$k AND id=$id", ("$k", kind), ("$id", id)); return cmd.ExecuteScalar() != null; }
    public Task SaveSessionAsync(SessionData data) => WriteAsync(c => { using var tx=c.BeginTransaction();SaveSession(c,data);tx.Commit(); });
    private void SaveSession(SqliteConnection c, SessionData data)
    {
        if (Dead(c, "session", data.Id) || Dead(c, "project", data.ProjectId)) throw new InvalidOperationException("已删除会话的旧保存已拒绝。");
        bool wasLearning = false;
        using (var existing = Command(c, "SELECT payload FROM sessions WHERE id=$id", ("$id", data.Id)))
            if (existing.ExecuteScalar() is byte[] bytes)
            {
                var saved = Unpack<SessionData>(bytes); wasLearning = saved.AllowLearning;
                data = data with { LearnedVersions = saved.LearnedVersions.Concat(data.LearnedVersions).Distinct().ToList() };
                if (saved.LearningRevision > data.LearningRevision)
                    data = data with { AllowLearning = saved.AllowLearning, LearningRevision = saved.LearningRevision };
            }
        using var cmd = Command(c, "INSERT INTO sessions(id,project,created,revision,payload) VALUES($id,$p,$at,$v,$b) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload WHERE excluded.revision>=sessions.revision", ("$id",data.Id),("$p",data.ProjectId),("$at",data.CreatedAt.ToString("O")),("$v",data.Revision),("$b",Pack(data))); if(cmd.ExecuteNonQuery()>0&&!data.AllowLearning)
        {
            // Evidence is only ever added while the stored session allows learning, so the full
            // vocabulary scan is needed only when learning was just turned off, not on every save.
            if(wasLearning)RemoveEvidence(c,e=>e.SessionId==data.Id);
            RemoveCorrectionSession(c,data.Id);
            RemoveTermObservationSession(c,data.Id);
        }
    }
    public Task SaveSegmentAsync(SessionData session, SegmentData data, bool learnCorrections=false, bool learnUsage=false) => WriteAsync(c =>
    {
        if(data.SessionId!=session.Id)throw new ArgumentException("片段与会话不匹配。");
        using var tx = c.BeginTransaction(); SaveSession(c, session);
        if (Dead(c,"segment",data.Id)) throw new InvalidOperationException("已清除片段的旧保存已拒绝。");
        using var cmd = Command(c, "INSERT INTO segments(id,session,task,task_order,sentence,revision,payload) VALUES($id,$s,$t,$o,$n,$v,$b) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload WHERE excluded.revision>=segments.revision AND segments.session=excluded.session", ("$id",data.Id),("$s",data.SessionId),("$t",data.TaskId),("$o",data.TaskOrder),("$n",data.SentenceId),("$v",data.Revision),("$b",Pack(data)));
        if (cmd.ExecuteNonQuery() > 0)
        {
            // Ordinary ASR persistence must not scan/decrypt the full vocabulary.
            InvalidateDomainProfiles(c, e => e.SegmentId == data.Id && (data.OutputState != OutputState.Published || e.SourceRevision != data.SourceRevision || e.EditRevision != data.EditRevision));
            if(data.EditRevision>0||data.SupersededByAsrReview)
            {
                RemoveEvidence(c, e => e.SegmentId == data.Id && (data.SupersededByAsrReview || data.OutputState == OutputState.Deleted || e.SourceRevision != data.SourceRevision || e.EditRevision != data.EditRevision));
                if(data.EditRevision>0)SyncCorrections(c,session,data,learnCorrections);
            }
            SyncTermObservations(c,session,data,learnUsage);
        }
        tx.Commit();
    });
    public Task SaveTermAsync(TermData term) => WriteAsync(c => {using var tx=c.BeginTransaction();SaveTerm(c,term);tx.Commit();});
    private void SaveTerm(SqliteConnection c,TermData term)
    {
        term.Validate(); if (Dead(c,"term",term.Id) || Dead(c,"project",term.Scope)) throw new InvalidOperationException("已删除词条的旧保存已拒绝。");
        TermData? previous=null;
        using(var query=Command(c,"SELECT payload FROM terms WHERE id=$id",("$id",term.Id)))
            if(query.ExecuteScalar() is byte[] bytes)previous=Unpack<TermData>(bytes);
        using var cmd = Command(c, "INSERT INTO terms(id,scope,revision,payload) VALUES($id,$s,$v,$b) ON CONFLICT(id) DO UPDATE SET scope=excluded.scope,revision=excluded.revision,payload=excluded.payload WHERE excluded.revision>=terms.revision", ("$id",term.Id),("$s",term.Scope),("$v",term.Revision),("$b",Pack(term)));
        if(cmd.ExecuteNonQuery()>0&&previous!=null&&(previous.Text!=term.Text||previous.Scope!=term.Scope))
        {
            using var clear=Command(c,"DELETE FROM term_observations WHERE term=$id",("$id",term.Id));clear.ExecuteNonQuery();
            using var clearArchive=Command(c,"DELETE FROM term_stats_archive WHERE term=$id",("$id",term.Id));clearArchive.ExecuteNonQuery();
        }
    }
    public Task ImportTermsAsync(IReadOnlyList<TermData> batch) => WriteAsync(c=>{using var tx=c.BeginTransaction();foreach(var term in batch)SaveTerm(c,term);tx.Commit();});
    public Task SaveProjectAsync(Project project) => WriteAsync(c => { if (Dead(c,"project",project.Id)) throw new InvalidOperationException("项目已删除。"); using var cmd=Command(c,"INSERT INTO projects(id,revision,payload) VALUES($id,$v,$b) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload WHERE excluded.revision>=projects.revision",("$id",project.Id),("$v",project.Revision),("$b",Pack(project))); cmd.ExecuteNonQuery(); });
    public Task<List<Project>> ProjectsAsync() => Task.Run(() => RunWithBusyRetry(() => { using var c=Open(); using var cmd=Command(c,"SELECT payload FROM projects ORDER BY rowid"); using var r=cmd.ExecuteReader(); var list=new List<Project>(); while(r.Read())list.Add(Unpack<Project>((byte[])r[0])); return list; }));
    public Task<List<TermData>> TermsAsync(string scope) => Task.Run(() => RunWithBusyRetry(() => { using var c=Open();return ReadTermsWithUsage(c,scope); }));
    public Task<HashSet<string>> SuppressedAsync(string scope) => Task.Run(() => RunWithBusyRetry(() => ReadSuppressed(c: null, scope)));
    private HashSet<string> ReadSuppressed(SqliteConnection? c, string scope)
    {
        bool owns = c == null;
        var conn = c ?? Open();
        try
        {
            using var cmd = Command(conn, "SELECT payload FROM suppression WHERE scope=$s OR scope='*'", ("$s", scope));
            using var r = cmd.ExecuteReader();
            var list = new HashSet<string>(StringComparer.Ordinal);
            while (r.Read()) list.Add(Unpack<string>((byte[])r[0]));
            return list;
        }
        finally { if (owns) conn.Dispose(); }
    }
    private UserHabitProfile ReadHabitProfile(SqliteConnection c, string project)
    {
        using var cmd = Command(c, "SELECT payload FROM habit_profiles WHERE project=$p", ("$p", project));
        return cmd.ExecuteScalar() is byte[] bytes ? Unpack<UserHabitProfile>(bytes) : new UserHabitProfile { ProjectId = project };
    }
    public Task<UserHabitProfile> HabitProfileAsync(string project) => Task.Run(() => RunWithBusyRetry(() => { using var c = Open(); return ReadHabitProfile(c, project); }));
    public Task SaveHabitProfileAsync(UserHabitProfile profile) => WriteAsync(c =>
    {
        if (Dead(c, "project", profile.ProjectId)) return;
        SaveHabitProfile(c, profile);
    });
    private void SaveHabitProfile(SqliteConnection c, UserHabitProfile profile)
    {
        using var cmd = Command(c, "INSERT INTO habit_profiles(project,payload) VALUES($p,$b) ON CONFLICT(project) DO UPDATE SET payload=excluded.payload",
            ("$p", profile.ProjectId), ("$b", Pack(profile)));
        cmd.ExecuteNonQuery();
    }
    public Task ResetHabitProfileAsync(string project) => WriteAsync(c =>
    {
        using var cmd = Command(c, "DELETE FROM habit_profiles WHERE project=$p", ("$p", project));
        cmd.ExecuteNonQuery();
    });
    public Task<(List<TermData> Terms, HashSet<string> Suppressed, List<TermData> ActiveCorrections, DomainProfile? DomainProfile, UserHabitProfile HabitProfile)> LoadLexiconBundleAsync(string project) =>
        Task.Run(() => RunWithBusyRetry(() =>
        {
            using var c = Open();
            using var tx = c.BeginTransaction(deferred: true);
            var terms = ReadTermsWithUsage(c, project);
            var suppressed = ReadSuppressed(c, project);
            var decisions = ReadAllCorrectionDecisions(c);
            var termMap = ReadTermsCached(c, null).ToDictionary(t => t.Id);
            var status = AnalyzeCorrectionDecisions(decisions, termMap, project);
            var activeCorrections = decisions.Where(d => status[d.Id].Valid).Select(d => MappingTerm(d, termMap[d.TermId!]))
                .DistinctBy(t => (t.Id, t.Alias, t.Text)).ToList();
            var domain = ReadDomainProfile(c, project);
            var habit = ReadHabitProfile(c, project);
            tx.Commit();
            return (terms, suppressed, activeCorrections, domain, habit);
        }));
    public Task<List<SegmentData>> SegmentsAsync(string session) => Task.Run(() => { using var c=Open(); using var cmd=Command(c,"SELECT payload FROM segments WHERE session=$s ORDER BY task_order,sentence",("$s",session)); using var r=cmd.ExecuteReader(); var list=new List<SegmentData>(); while(r.Read())list.Add(Unpack<SegmentData>((byte[])r[0]) with { SaveState=SaveState.Saved }); return list; });
    public Task<List<MemoryHit>> SearchAsync(string? project, string query, DateTimeOffset? since, CancellationToken token) => Task.Run(() =>
    {
        var hits=new List<MemoryHit>(); long after=long.MaxValue;
        using var c=Open();
        while(hits.Count<500)
        {
            token.ThrowIfCancellationRequested();
            using var cmd=Command(c,"SELECT rowid,payload FROM sessions WHERE rowid<$after AND ($p IS NULL OR project=$p) AND ($d IS NULL OR created>=$d) ORDER BY rowid DESC LIMIT 100",("$after",after),("$p",project),("$d",since?.ToString("O")));
            var batch=new List<SessionData>(); using(var reader=cmd.ExecuteReader()){while(reader.Read()){after=reader.GetInt64(0);batch.Add(Unpack<SessionData>((byte[])reader[1]));}}
            if(batch.Count==0)break;
            foreach(var session in batch)
            {
                token.ThrowIfCancellationRequested(); string snippet=session.WholePolishState=="Completed"?JsonCodec.Take(session.WholePolishText,160):""; int count=0; bool found=query.Length==0||session.Title.Contains(query,StringComparison.OrdinalIgnoreCase)||(session.WholePolishState=="Completed"&&session.WholePolishText.Contains(query,StringComparison.OrdinalIgnoreCase));
                using var parts=Command(c,"SELECT payload FROM segments WHERE session=$id ORDER BY task_order,sentence",("$id",session.Id));
                using var reader=parts.ExecuteReader();
                while(reader.Read())
                {
                    token.ThrowIfCancellationRequested();var s=Unpack<SegmentData>((byte[])reader[0]);if(s.OutputState==OutputState.Deleted)continue;count++;
                    string current=s.FinalText.Length>0?s.FinalText:s.RawText.Length>0?s.RawText:s.PartialText;
                    bool match=current.Contains(query,StringComparison.OrdinalIgnoreCase)||s.RawText.Contains(query,StringComparison.OrdinalIgnoreCase);
                    if(snippet.Length==0&&(match||query.Length==0))snippet=JsonCodec.Take(current,160);
                    found|=match;
                }
                if(found)hits.Add(new(session,snippet,count));if(hits.Count>=500)break;
            }
        }
        return hits.OrderByDescending(h=>h.Session.CreatedAt).ToList();
    },token);
    public Task SaveUsageAsync(UsageData data) => WriteAsync(c => { using var cmd=Command(c,"INSERT INTO usage(day,purpose,input,output,unknown,audio) VALUES($d,$p,$i,$o,$u,$a)",("$d",UtcDay(data.At)),("$p",data.Purpose),("$i",data.InputTokens),("$o",data.OutputTokens),("$u",data.Unknown?1:0),("$a",data.AudioSeconds));cmd.ExecuteNonQuery(); });
    public Task<List<UsageData>> UsageAsync() => Task.Run(() => { using var c=Open();using var cmd=Command(c,"SELECT day,purpose,SUM(input),SUM(output),SUM(unknown),SUM(audio) FROM usage GROUP BY day,purpose ORDER BY day DESC LIMIT 200");using var r=cmd.ExecuteReader();var list=new List<UsageData>();while(r.Read())list.Add(new(r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4)>0,DateTimeOffset.ParseExact(r.GetString(0),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal),r.GetDouble(5)));return list; });
    private static void Tombstone(SqliteConnection c,string kind,string id){using var cmd=Command(c,"INSERT OR IGNORE INTO tombstones(kind,id) VALUES($k,$id)",("$k",kind),("$id",id));cmd.ExecuteNonQuery();}
    public Task DeleteTermAsync(TermData term) => WriteAsync(c => { using var tx=c.BeginTransaction();Tombstone(c,"term",term.Id);UnlinkCorrectionTerm(c,term.Id);using(var cmd=Command(c,"DELETE FROM terms WHERE id=$id",("$id",term.Id)))cmd.ExecuteNonQuery();RemoveCachedTerm(term.Id);using(var cmd=Command(c,"INSERT OR REPLACE INTO suppression(id,scope,payload) VALUES($id,$s,$b)",("$id",term.Id),("$s",term.Scope),("$b",Pack(term.Key))))cmd.ExecuteNonQuery();tx.Commit(); });
    public Task DeleteSessionAsync(string id) => WriteAsync(c => DeleteSession(c,id));
    private void DeleteSession(SqliteConnection c,string id)
    {
        using var tx=c.BeginTransaction(); Tombstone(c,"session",id);
        using(var cmd=Command(c,"DELETE FROM sessions WHERE id=$id",("$id",id)))cmd.ExecuteNonQuery();
        RemoveEvidence(c,e=>e.SessionId==id);RemoveCorrectionSession(c,id);tx.Commit();
    }
    public Task RemoveSegmentEvidenceAsync(string id) => WriteAsync(c => { using var tx=c.BeginTransaction();RemoveEvidence(c,e=>e.SegmentId==id);tx.Commit(); });
    private void RemoveEvidence(SqliteConnection c,Func<TermEvidence,bool> remove)
    {
        InvalidateDomainProfiles(c,remove);
        var all=ReadTermsCached(c,null);
        foreach(var term in all.Where(t=>t.Evidence.Any(remove)))
        {
            var keep=term.Evidence.Where(e=>!remove(e)).ToList();
            bool inferred = term.PredictionHeardForm.Length > 0;
            if (term.Origin == "Extracted" && keep.Count == 0 ||
                term.Origin == "AutoTrial" && term.State != TermState.Disabled && keep.Count == 0 ||
                term.Origin == "Predicted" && term.State != TermState.Disabled && (keep.Count == 0 || inferred))
            {
                Tombstone(c, "term", term.Id);
                UnlinkCorrectionTerm(c, term.Id);
                using var delete = Command(c, "DELETE FROM terms WHERE id=$id", ("$id", term.Id));
                delete.ExecuteNonQuery();
                RemoveCachedTerm(term.Id);
                continue;
            }
            // A confirmed or disabled spelling is a user decision. Drop the
            // model's explanation and heard form when its evidence is withdrawn.
            var changed = term with { Evidence = keep, Revision = term.Revision + 1 };
            if (inferred || term.Origin == "Predicted" && keep.Count == 0)
                changed = changed.WithoutPrediction();
            using var update = Command(c, "UPDATE terms SET payload=$b,revision=$v WHERE id=$id", ("$b", Pack(changed)), ("$v", changed.Revision), ("$id", changed.Id));
            update.ExecuteNonQuery();
        }
    }
    public async Task DeleteProjectAsync(string project)
    {
        var sessions=await SearchAsync(project,"",null,CancellationToken.None);
        // Mark the project first, so delayed saves cannot recreate any of its sessions.
        await WriteAsync(c=>Tombstone(c,"project",project));
        while(sessions.Count>0){foreach(var s in sessions)await DeleteSessionAsync(s.Session.Id);sessions=await SearchAsync(project,"",null,CancellationToken.None);}
        await WriteAsync(c=>{using var tx=c.BeginTransaction();using(var profile=Command(c,"DELETE FROM domain_profiles WHERE project=$p",("$p",project)))profile.ExecuteNonQuery();using(var habit=Command(c,"DELETE FROM habit_profiles WHERE project=$p",("$p",project)))habit.ExecuteNonQuery();using(var stats=Command(c,"DELETE FROM term_stats_archive WHERE project=$p",("$p",project)))stats.ExecuteNonQuery();using(var cmd=Command(c,"DELETE FROM corrections WHERE project=$p",("$p",project)))cmd.ExecuteNonQuery();using(var cmd=Command(c,"DELETE FROM terms WHERE scope=$p",("$p",project)))cmd.ExecuteNonQuery();using(var cmd=Command(c,"DELETE FROM projects WHERE id=$p",("$p",project)))cmd.ExecuteNonQuery();using(var cmd=Command(c,"DELETE FROM suppression WHERE scope=$p",("$p",project)))cmd.ExecuteNonQuery();PruneTermCache(c);tx.Commit();});
    }
    public async Task RetainAsync(int? days,CancellationToken token=default,Func<string,Task>? onDeleted=null)
    {
        if(days==null)return; var cutoff=DateTimeOffset.UtcNow.AddDays(-days.Value);
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var batch=await Task.Run(()=>{using var c=Open();using var cmd=Command(c,"SELECT id FROM sessions WHERE created<$at LIMIT 100",("$at",cutoff.ToString("O")));using var r=cmd.ExecuteReader();var ids=new List<string>();while(r.Read())ids.Add(r.GetString(0));return ids;});
            if(batch.Count==0)break;
            foreach(var id in batch)
            {
                token.ThrowIfCancellationRequested();await DeleteSessionAsync(id);
                // Reconcile in-memory retry state immediately after each committed deletion,
                // including when a later deletion or cancellation ends this maintenance pass.
                if(onDeleted!=null)await onDeleted(id);
            }
        }
    }
    public Task CheckpointAsync() => WriteAsync(c=>{using var cmd=Command(c,"PRAGMA wal_checkpoint(TRUNCATE)");cmd.ExecuteNonQuery();});
    public async ValueTask DisposeAsync() { writes.Writer.TryComplete(); await writer.WaitAsync(TimeSpan.FromSeconds(3)); SqliteConnection.ClearAllPools(); }
}
