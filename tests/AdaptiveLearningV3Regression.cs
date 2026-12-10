using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RealtimeTranscription.Core;
using RealtimeTranscription.Desktop;
using RealtimeTranscription.Desktop.Input;
using RealtimeTranscription.Infrastructure;

internal static class AdaptiveLearningV3Regression
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    private static void Check(bool condition, string message = "v3.0 自适应学习回归断言失败")
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class CountingProtector : IProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public int ProtectCalls;
        public int UnprotectCalls;

        public byte[] Protect(byte[] plain)
        {
            Interlocked.Increment(ref ProtectCalls);
            byte[] nonce = RandomNumberGenerator.GetBytes(12), cipher = new byte[plain.Length], tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag);
            return [.. nonce, .. tag, .. cipher];
        }

        public byte[] Unprotect(byte[] data)
        {
            Interlocked.Increment(ref UnprotectCalls);
            byte[] plain = new byte[data.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
            return plain;
        }
    }

    private sealed class ScriptedTurn
    {
        public readonly ScriptedSocket Socket = new();
        public readonly TaskCompletionSource<StubCapture> Capture = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class StubCapture(Func<byte[], CancellationToken, ValueTask> send, Action<float> level) : IAudioCapture
    {
        private int stopped;
        private long samples;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string EndpointId => "v3-stub-mic";
        public string FormatDescription => "PCM16 16000 Hz mono";
        public string Diagnostic => FormatDescription;
        public string? FailureMessage => null;
        public string? QualityWarning => null;
        public long SamplesSent => Interlocked.Read(ref samples);
        public void Start() => Started.TrySetResult();
        public async Task EmitVoiceAsync()
        {
            await send(new byte[3200], CancellationToken.None);
            Interlocked.Add(ref samples, 1600);
            level(0.05f);
        }
        public void RequestStop() => Interlocked.Exchange(ref stopped, 1);
        public void Abort() => RequestStop();
        public Task StopAsync(CancellationToken token) { RequestStop(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { RequestStop(); return ValueTask.CompletedTask; }
    }

    private sealed class PttHarness : IAsyncDisposable
    {
        public readonly string Folder = Path.Combine(Path.GetTempPath(), "VoiceInputV3Ptt-" + Guid.NewGuid().ToString("N"));
        public readonly CountingProtector Protector = new();
        public AppController App { get; private set; } = null!;
        private readonly Queue<ScriptedTurn> queue = new();

        public ScriptedTurn EnqueueTurn(string finalText)
        {
            var t = new ScriptedTurn();
            t.Socket.FinalText = finalText;
            queue.Enqueue(t);
            return t;
        }

        public static async Task<PttHarness> CreateAsync(AppSettings? customSettings = null, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? http = null)
        {
            var h = new PttHarness();
            var settings = (customSettings ?? new AppSettings()) with
            {
                LegacyEndpoint = true,
                DictationOnly = false,
                DirectInput = true,
                HighAccuracyEnabled = false,
                PolishEnabled = false,
                SmartPunctuationEnabled = true,
                SaveMemory = true,
                AllowLearning = true,
                AdaptiveLearningEnabled = true,
                LearnCorrections = true,
                UseLexicon = true,
                DynamicLexicon = true,
                DailyExtractionTokens = 1_000_000
            };
            new SettingsStore(h.Folder, h.Protector).Save(settings, new("TEST_ONLY", "TEST_ONLY"));
            ScriptedTurn? current = null;
            h.App = new AppController(
                h.Folder,
                h.Protector,
                new RegressionHandler(http ?? ((_, _) => throw new Exception("Unexpected cloud request"))),
                (_, send, _, level) =>
                {
                    var turn = current ?? h.queue.Dequeue();
                    current = null;
                    var cap = new StubCapture(send, level);
                    turn.Capture.TrySetResult(cap);
                    return cap;
                },
                receive =>
                {
                    var turn = h.queue.Dequeue();
                    current = turn;
                    return new BailianClient(receive, turn.Socket, (_, _, _) => Task.CompletedTask);
                });
            await h.App.InitializeAsync();
            return h;
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            try { Directory.Delete(Folder, true); } catch (IOException) { }
        }
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        // =====================================================================
        // PHASE 1: Zero-Lag Snapshot, Aho-Corasick & 3-Tier Metabolic Lexicon
        // =====================================================================
        await test("v3.0 Phase 1: 750词满载快照热路径0查库0解密(<0.05ms)与百字单趟Aho-Corasick(<0.1ms)", async () =>
        {
            string folder = Path.Combine(Path.GetTempPath(), "VoiceInputV3Perf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var protector = new CountingProtector();
                new SettingsStore(folder, protector).Save(new AppSettings
                {
                    LegacyEndpoint = true,
                    UseLexicon = true,
                    DynamicLexicon = true,
                    AdaptiveLearningEnabled = true
                }, new("TEST_ONLY", "TEST_ONLY"));

                await using var app = new AppController(folder, protector, new RegressionHandler((_, _) => throw new Exception("No HTTP")));
                await app.InitializeAsync();

                var now = DateTimeOffset.UtcNow;
                var coreTerms = Enumerable.Range(0, 600).Select(i => new TermData
                {
                    Scope = "default",
                    Text = i < 300 ? $"专名术语{i:D3}" : $"核心词汇{i:D3}",
                    Alias = i < 300 ? $"误识术语{i:D3}" : "",
                    Origin = i < 100 ? "Manual" : "AutoPromoted",
                    State = TermState.Enabled,
                    Weight = 4,
                    UpdatedAt = now.AddMinutes(-i)
                });
                var trialTerms = Enumerable.Range(0, 150).Select(i => new TermData
                {
                    Scope = "default",
                    Text = $"试用新词{i:D3}",
                    Origin = "AutoTrial",
                    State = TermState.Enabled,
                    Weight = 2,
                    UpdatedAt = now.AddMinutes(-i)
                });
                await app.ImportTermsAsync(coreTerms.Concat(trialTerms).ToArray());
                Check(app.Terms.Count == CompiledLexicon.MaxScopeTerms, $"满载应为 750 词，实际 {app.Terms.Count}");

                // Build matcher with 750 terms + 300 active correction rules.
                var mappings = app.Terms.Where(t => t.Alias.Length > 0).ToArray();
                Check(mappings.Length == 300, "应包含 300 条自动纠错规则");
                var snapshot = CompiledLexicon.Compile("default", app.Terms, new HashSet<string>(), mappings, null, app.HabitProfile, app.Settings, true, now);

                // Warm up JIT.
                _ = app.NextHotwords();
                const string sample100 = "今天在离子束实验线上检查误识术语007与误识术语128的磁场稳定性，同时核对核心词汇450、买入A股100手以及束流电流100mA在SuperJUNA对照组的表现，确保百字长句单趟扫描零回溯且完全精准。";
                _ = snapshot.Matcher.Scan(sample100, applyCorrections: true);

                int decryptBefore = Volatile.Read(ref protector.UnprotectCalls);
                var swHotwords = Stopwatch.StartNew();
                for (int i = 0; i < 200; i++)
                {
                    var hot = app.NextHotwords();
                    Check(hot.Count == CompiledLexicon.MaxL0Hotwords);
                }
                swHotwords.Stop();
                int decryptAfter = Volatile.Read(ref protector.UnprotectCalls);
                double avgHotwordMs = swHotwords.Elapsed.TotalMilliseconds / 200.0;
                Check(decryptAfter == decryptBefore, $"起录热路径不应触发 DPAPI 解密：{decryptBefore} -> {decryptAfter}");
                Check(avgHotwordMs < 0.05, $"起录快照读取平均耗时应 < 0.05ms，实际 {avgHotwordMs:F4}ms");

                // Save a single new term and verify ciphertext cache avoids re-decrypting all 750 unchanged rows!
                int beforeSingleUpdate = Volatile.Read(ref protector.UnprotectCalls);
                await app.SaveTermAsync(app.Terms.First(t => t.Origin == "Manual") with { Weight = 5 });
                int decryptDelta = Volatile.Read(ref protector.UnprotectCalls) - beforeSingleUpdate;
                Check(decryptDelta <= 10, $"密文缓存生效时单条更新不应全库重解密 750 词，实际解密 {decryptDelta} 次");

                var swScan = Stopwatch.StartNew();
                LexiconScanResult lastScan = null!;
                for (int i = 0; i < 200; i++)
                    lastScan = snapshot.Matcher.Scan(sample100, applyCorrections: true);
                swScan.Stop();
                double avgScanMs = swScan.Elapsed.TotalMilliseconds / 200.0;
                Check(avgScanMs < 0.1, $"百字 Aho-Corasick 单趟扫描平均耗时应 < 0.1ms，实际 {avgScanMs:F4}ms");
                Check(lastScan.Corrections.Text.Contains("专名术语007") && lastScan.Corrections.Text.Contains("专名术语128")
                    && lastScan.Corrections.Edits.Count == 2, "Aho-Corasick 未精确替换两条命中纠错规则");
                Check(lastScan.ProtectedTerms.Contains("专名术语007") && lastScan.ProtectedTerms.Contains("核心词汇450"),
                    "替换后新生成的专名应进入润色保护集合");
            }
            finally { Directory.Delete(folder, true); }
        });

        await test("v3.0 Phase 1: 端点感知词边界精确放行『买入A股100手』『100mA』并拦截『SuperJUNA』『JUNA2』", () =>
        {
            var terms = new[]
            {
                new TermData { Id = "t1", Text = "A股", State = TermState.Enabled, Protect = true },
                new TermData { Id = "t2", Text = "mA", State = TermState.Enabled, Protect = true },
                new TermData { Id = "t3", Text = "JUNA", State = TermState.Enabled, Protect = true },
                new TermData { Id = "t4", Text = "4H-SiC", State = TermState.Enabled, Protect = true }
            };
            var matcher = new AhoCorasickMatcher(terms, []);
            var hit = matcher.Scan("今日买入A股100手，注入4H-SiC衬底束流100mA，并在JUNA靶室测试。", false);
            Check(hit.ProtectedTerms.SequenceEqual(["A股", "4H-SiC", "mA", "JUNA"]),
                $"合法端点边界漏匹配：{string.Join(",", hit.ProtectedTerms)}");

            var blocked = matcher.Scan("对比SuperJUNA、JUNA2、v2mA与BA股代码的误触发情况。", false);
            Check(!blocked.ProtectedTerms.Contains("JUNA") && !blocked.ProtectedTerms.Contains("mA") && !blocked.ProtectedTerms.Contains("A股"),
                $"内部英文标识符误命中：{string.Join(",", blocked.ProtectedTerms)}");
            return Task.CompletedTask;
        });

        await test("v3.0 Phase 1: 三层定容新陈代谢淘汰（L2 14天/150词、L1 180天/600词）永不误删手工与禁用词", async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var pool = new List<TermData>
            {
                new() { Id = "manual-old", Text = "永久手工词", Origin = "Manual", UpdatedAt = now.AddDays(-400) },
                new() { Id = "pinned-old", Text = "永久置顶词", Origin = "Extracted", Pinned = true, UpdatedAt = now.AddDays(-400) },
                new() { Id = "disabled-old", Text = "永久禁用词", Origin = "Predicted", State = TermState.Disabled, UpdatedAt = now.AddDays(-400) },
                new() { Id = "expired-trial", Text = "过期试用词", Origin = "AutoTrial", UpdatedAt = now.AddDays(-15), UsageCount = 0 }
            };

            // Add 155 active L2 trial terms (5 overflow) + 600 AutoPromoted L1 terms (including 5 >180d zero-hit).
            for (int i = 0; i < 155; i++)
                pool.Add(new() { Id = $"l2-{i:D3}", Text = $"试用词{i:D3}", Origin = "AutoTrial", UpdatedAt = now.AddHours(-i), Weight = i == 154 ? 1 : 3 });
            for (int i = 0; i < 600; i++)
                pool.Add(new()
                {
                    Id = $"l1-{i:D3}",
                    Text = $"晋升词{i:D3}",
                    Origin = "AutoPromoted",
                    UpdatedAt = i < 5 ? now.AddDays(-200) : now.AddDays(-10),
                    UsageCount = i < 5 ? 0 : 3
                });

            var (kept, evicted) = CompiledLexicon.EvictOverflow(pool, "default", now);
            Check(kept.Count <= CompiledLexicon.MaxScopeTerms, $"淘汰后总词数超限：{kept.Count}");
            Check(kept.Count(CompiledLexicon.IsTrialSandbox) <= CompiledLexicon.MaxL2TrialTerms, "L2 沙箱词数超限 150");
            Check(kept.Count(t => !CompiledLexicon.IsTrialSandbox(t)) <= CompiledLexicon.MaxL1CoreTerms, "L1 核心词数超限 600");
            Check(kept.Any(t => t.Id == "manual-old") && kept.Any(t => t.Id == "pinned-old") && kept.Any(t => t.Id == "disabled-old"),
                "手工、置顶或禁用词条被误淘汰");
            Check(evicted.Any(t => t.Id == "expired-trial"), "超过14天零命中的试用词未被淘汰");
            Check(Enumerable.Range(0, 5).All(i => evicted.Any(t => t.Id == $"l1-{i:D3}")), "超过180天零命中的自动晋升词应优先淘汰");

            // End-to-end repository check: when 750 seats are full with trial terms, saving a Manual term evicts a trial term rather than throwing!
            await using var f = await ControllerFixture.Create();
            var seed750 = Enumerable.Range(0, 600).Select(i => new TermData { Text = $"手动基座{i:D3}", Origin = "Manual" })
                .Concat(Enumerable.Range(0, 150).Select(i => new TermData { Text = $"沙箱占位{i:D3}", Origin = "AutoTrial", UpdatedAt = now.AddMinutes(-i) }))
                .ToArray();
            await f.App.ImportTermsAsync(seed750);
            Check(f.App.Terms.Count == 750);
            await f.App.SaveTermAsync(new TermData { Text = "新增核心手工词", Origin = "Manual" });
            Check(f.App.Terms.Count == 750 && f.App.Terms.Any(t => t.Text == "新增核心手工词"),
                "满池存在可淘汰 L2 词条时，新增手工词应静默腾退最冷试用词");
        });

        await test("v3.0 Phase 1: 证据引文硬封顶(<=3条×80字)与空闲CompactIdleAsync折叠30天旧观测且保持user_version=3", async () =>
        {
            string longQuote = new string('前', 90) + "目标专名" + new string('后', 90);
            var many = Enumerable.Range(0, 8)
                .Select(i => new TermEvidence($"sess-{i}", $"seg-{i}", 1, 0, longQuote, false))
                .ToList();
            var capped = CompiledLexicon.CapEvidence(many, "目标专名");
            Check(capped.Count == 3 && capped.All(e => JsonCodec.Count(e.Quote) <= 80 && e.Quote.Contains("目标专名")),
                "证据裁剪未限制在 3 条 × 80 字或丢失目标词中心");

            string folder = Path.Combine(Path.GetTempPath(), "VoiceInputV3Compact-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string dbPath = Path.Combine(folder, "memory.db");
                await using var repo = new MemoryRepository(dbPath, new CountingProtector());
                await repo.InitializeAsync();
                var term = new TermData { Scope = "default", Text = "等离子体鞘层", Origin = "Manual" };
                await repo.SaveUserTermAsync(term);

                var now = DateTimeOffset.UtcNow;
                for (int i = 0; i < 6; i++)
                {
                    var s = new SessionData { Id = $"old-sess-{i}", CreatedAt = now };
                    var seg = new SegmentData
                    {
                        Id = $"old-seg-{i}",
                        SessionId = s.Id,
                        TaskId = $"t-{i}",
                        TaskOrder = 1,
                        SentenceId = 1,
                        RawText = "测量等离子体鞘层厚度。",
                        FinalText = "测量等离子体鞘层厚度。",
                        AsrState = AsrState.Confirmed,
                        OutputState = OutputState.Published,
                        SourceRevision = 1
                    };
                    await repo.SaveSegmentAsync(s, seg, learnCorrections: false, learnUsage: true);
                }
                Check((await repo.TermsAsync("default")).Single().UsageCount == 6);

                await repo.CompactIdleAsync("default", now.AddDays(45), CancellationToken.None);
                var after = (await repo.TermsAsync("default")).Single();
                Check(after.UsageCount == 6 && after.DecayedUsageScore > 0, $"折叠归档后累计命中丢失：{after.UsageCount}");

                await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
                await conn.OpenAsync();
                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT COUNT(*) FROM term_observations; SELECT COUNT(*) FROM term_stats_archive; PRAGMA user_version;";
                await using var reader = await checkCmd.ExecuteReaderAsync();
                await reader.ReadAsync(); long liveRows = reader.GetInt64(0);
                await reader.NextResultAsync(); await reader.ReadAsync(); long archiveRows = reader.GetInt64(0);
                await reader.NextResultAsync(); await reader.ReadAsync(); long userVersion = reader.GetInt64(0);
                Check(liveRows == 0 && archiveRows == 1 && userVersion == 3,
                    $"旧观测未折叠进归档表或破坏了 schema 版本：live={liveRows}, archive={archiveRows}, v={userVersion}");
            }
            finally { Directory.Delete(folder, true); }
        });

        // =====================================================================
        // PHASE 2: Filter Fixes, Budget Refund & L0 / AsrContext Quotas
        // =====================================================================
        await test("v3.0 Phase 2: $20/users'保护跨度修复与UTF-8/C++/正则化/傅里叶/长中文分句纠错提取", () =>
        {
            var mappings = new[]
            {
                new TermData { Id = "m1", Text = "DeepSeek", Alias = "DeapSeek", Scope = "default", State = TermState.Enabled },
                new TermData { Id = "m2", Text = "Qwen", Alias = "Qwin", Scope = "default", State = TermState.Enabled }
            };
            var applied = ConfirmedCorrections.Apply(
                "本月花费$20订阅DeapSeek，并为users'团队配置Qwin接口。",
                mappings,
                "default");
            Check(applied.Text == "本月花费$20订阅DeepSeek，并为users'团队配置Qwen接口。" && applied.Edits.Count == 2,
                $"$20 或 users' 仍锁死后文纠错：{applied.Text}");

            foreach (var (before, after, expectedOld, expectedNew) in new[]
            {
                ("编码改为UTF8格式。", "编码改为UTF-8格式。", "UTF8", "UTF-8"),
                ("升级GPT4模型。", "升级GPT-4模型。", "GPT4", "GPT-4"),
                ("底层用C加加编写。", "底层用C++编写。", "C加加", "C++"),
                ("加入L2正责化项。", "加入L2正则化项。", "正责化", "正则化"),
                ("放大器引入付反馈。", "放大器引入负反馈。", "付反馈", "负反馈"),
                ("求解飞线性方程。", "求解非线性方程。", "飞线性", "非线性"),
                ("采用吴监督预训练。", "采用无监督预训练。", "吴监督", "无监督"),
                ("执行快速傅叶变换。", "执行快速傅里叶变换。", "傅叶", "傅里叶"),
                ("我们在今天下午召开的跨部门技术评审会议上重点讨论了束流磁钢度校准方案的细节。",
                 "我们在今天下午召开的跨部门技术评审会议上重点讨论了束流磁刚度校准方案的细节。",
                 "磁钢度", "磁刚度")
            })
            {
                var detected = CorrectionRules.Detect(before, after);
                Check(detected.Any(d => d.Original.Contains(expectedOld) && d.Corrected.Contains(expectedNew))
                    && detected.All(d => ConfirmedCorrections.IsSafePair(d.Original, d.Corrected)),
                    $"技术词汇纠错被误杀：{before} -> {after} ({JsonSerializer.Serialize(detected)})");
            }

            // Safety invariants must still reject real polarity flips and number modifications.
            Check(CorrectionRules.Detect("可以提交生产环境。", "不可以提交生产环境。").Count == 0, "真实否定极性翻转不应通过");
            Check(!ConfirmedCorrections.IsSafePair("延迟20ms", "延迟30ms"), "数字篡改不应通过安全校验");
            return Task.CompletedTask;
        });

        await test("v3.0 Phase 2: 裁剪边界确认纠错正确累计CorrectionCount且不强制置顶，取消/报错全额退还term_budget", async () =>
        {
            await using var f = await ControllerFixture.Create((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }));
            var s = await f.Seed("请核对束流磁钢度参数。");
            await f.App.LoadSessionAsync(s.Session);
            await f.App.EditAsync(s.Segment.Id, "请核对束流磁刚度参数。");
            await f.Settle();
            var cand = (await f.App.Repository.CorrectionsAsync("default")).Single();
            // User trims context boundaries during confirmation ("束流磁刚度" -> "磁刚度", alias "磁钢度").
            await f.App.ConfirmCorrectionAsync(cand, new CorrectionApproval("磁刚度", "磁钢度", "专业术语", "default", 4));
            var term = f.App.Terms.Single();
            Check(!term.Pinned && term.CorrectionCount >= 1,
                $"确认纠错不应强制 Pinned=true 且裁剪后应保留纠错计数：Pinned={term.Pinned}, Count={term.CorrectionCount}");

            // Trigger failing cloud extraction & generation and verify 100% of reserved term_budget is refunded (net 0).
            var extractProgress = await f.App.ExtractAllHistoryAsync(null, CancellationToken.None);
            Check(!extractProgress.Completed, $"HTTP 500 历史整理不应标记完成：{extractProgress.Note}");
            var generated = await f.App.GenerateLexiconAsync(new TermGenerationOptions("离子注入机束流光学", 10, "default", false), "TEST_ONLY", null, CancellationToken.None);
            Check(generated.Terms.Count == 0, "HTTP 500 词库生成应安全返回 0 词条");
            long netBudget = (await f.App.Repository.UsageAsync())
                .Where(u => u.Purpose == "term_budget")
                .Sum(u => u.InputTokens + u.OutputTokens);
            Check(netBudget == 0, $"请求失败后预留 term_budget 应全额退回 0，实际残留 {netBudget}");

            // DomainLexicon.Parse per-item malformed isolation.
            var ds1 = new SessionData { Id = "s1", ProjectId = "default", AllowLearning = true };
            var ds2 = new SessionData { Id = "s2", ProjectId = "default", AllowLearning = true };
            var dseg1 = new SegmentData { Id = "seg1", SessionId = "s1", RawText = "测试磁钢度与等离子体束流。", FinalText = "测试磁钢度与等离子体束流。", AsrState = AsrState.Confirmed, OutputState = OutputState.Published, SourceRevision = 1 };
            var dseg2 = new SegmentData { Id = "seg2", SessionId = "s2", RawText = "再次测量磁钢度与等离子体束流。", FinalText = "再次测量磁钢度与等离子体束流。", AsrState = AsrState.Confirmed, OutputState = OutputState.Published, SourceRevision = 1 };
            var samples = new[]
            {
                new DomainSample(ds1, dseg1, dseg1.RawText, Recent: true),
                new DomainSample(ds2, dseg2, dseg2.RawText, Recent: true)
            };
            string mixedJson = """
            {
              "topics": [
                {"name": 12345},
                {"name": "等离子体物理", "relevance": 5, "evidence": [{"source_segment_id": "seg1", "evidence_text": "等离子体束流"}]}
              ],
              "terms": [
                {"text": null, "relevance": "broken"},
                {"text": "磁刚度", "heard_form": "磁钢度", "topic": "等离子体物理", "relevance": 5, "difficulty": 5,
                 "risk_type": "homophone", "risk_reason": "钢与刚在普通话中同音混淆", "relation": "束流传输需要设定磁刚度", "confusion": "", "extended": true,
                 "evidence": [{"source_segment_id": "seg1", "evidence_text": "测试磁钢度"}, {"source_segment_id": "seg2", "evidence_text": "测量磁钢度"}]}
              ]
            }
            """;
            var parsed = DomainLexicon.Parse(mixedJson, samples, "default", DateTimeOffset.UtcNow);
            Check(parsed.Profile.Topics.Count == 1 && parsed.Terms.Count == 1 && parsed.Terms[0].Text == "磁刚度",
                "单条损坏 JSON 导致整批有效领域词丢失");
        });

        await test("v3.0 Phase 2: L0 200词配额25席保底槽、短英文缩写<=3限权、同窗口5分钟前文与400字互补AsrContext", async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var settings = new AppSettings
            {
                ProjectId = "default",
                UseLexicon = true,
                DynamicLexicon = true,
                DomainLexiconEnabled = true,
                AdaptiveLearningEnabled = true,
                SaveMemory = true,
                AllowLearning = true
            };
            var profile = new DomainProfile
            {
                ProjectId = "default",
                UpdatedAt = now,
                Topics = [new DomainTopic("离子注入机束流光学", 5, [])],
                ActiveTerms = Enumerable.Range(0, 15).Select(i => $"实证易混词{i:D2}").ToList()
            };

            var terms = new List<TermData>
            {
                new() { Id = "short-unpinned", Scope = "default", Text = "UI", Weight = 5, UsageCount = 10, LastUsedAt = now, Origin = "Manual", UpdatedAt = now },
                new() { Id = "short-pinned", Scope = "default", Text = "AI", Weight = 5, Pinned = true, Origin = "Manual", UpdatedAt = now }
            };
            for (int i = 0; i < 210; i++)
                terms.Add(new() { Id = $"core-{i}", Scope = "default", Text = $"高频老词{i:D3}", Weight = 4, UsageCount = 20, LastUsedAt = now.AddDays(-120), UpdatedAt = now.AddDays(-120) });

            for (int i = 0; i < 15; i++)
                terms.Add(new()
                {
                    Id = $"conf-{i}",
                    Scope = "default",
                    Text = $"实证易混词{i:D2}",
                    Origin = "Predicted",
                    PredictionHeardForm = $"误听词{i:D2}",
                    PredictionTopic = "离子注入机束流光学",
                    PredictionRelevance = 5,
                    PredictionDifficulty = i % 2 == 0 ? 5 : 3,
                    UpdatedAt = now
                });
            for (int i = 0; i < 15; i++)
                terms.Add(new() { Id = $"trial-{i}", Scope = "default", Text = $"活跃试用词{i:D2}", Origin = "AutoTrial", Weight = 2, UpdatedAt = now });

            var selected = CompiledLexicon.SelectHotwords(terms, settings, true, profile, now);
            Check(selected.Count == CompiledLexicon.MaxL0Hotwords, $"L0 应严格选满 200 词，实际 {selected.Count}");
            int reservedSelected = selected.Count(t => t.Origin is "Predicted" or "AutoTrial");
            Check(reservedSelected >= CompiledLexicon.ReservedDomainAndConfusionSlots,
                $"210 个老词不应挤死 25 席领域/易混/试用保底槽，实际入选 {reservedSelected}");
            Check(selected.Single(t => t.Text == "实证易混词00").Weight == 3 && selected.Single(t => t.Text == "实证易混词01").Weight == 2,
                "双轮实证易混词未按难度赋予 2–3 权重");
            Check(selected.FirstOrDefault(t => t.Text == "UI") is null or { Weight: <= 3 }, "未置顶 2 字母英文缩写权重未限制在 <=3");
            Check(selected.Single(t => t.Text == "AI").Weight == 5, "手动置顶缩写应保留用户权重 5");

            await using var f = await ControllerFixture.Create();
            var baseTime = DateTimeOffset.UtcNow;
            f.App.RecordWindowDelivery(0x1234, "上一轮正在讨论四极透镜的消色差包络匹配。", baseTime);
            Check(f.App.GetSameWindowPreviousContext(0x1234, baseTime.AddMinutes(2)).Contains("四极透镜"), "同窗口 5 分钟内应命中前文语境");
            Check(f.App.GetSameWindowPreviousContext(0x9999, baseTime.AddMinutes(1)) == "", "跨窗口不应串用前文语境");
            Check(f.App.GetSameWindowPreviousContext(0x1234, baseTime.AddMinutes(6)) == "", "超过 5 分钟应自动过期");

            string asrContext = CompiledLexicon.BuildAsrContext(
                selected,
                profile,
                f.App.GetSameWindowPreviousContext(0x1234, baseTime.AddMinutes(2)) + new string('补', 500));
            Check(JsonCodec.Count(asrContext) <= 400
                && asrContext.Contains("当前话题：离子注入机束流光学")
                && asrContext.Contains("前文语境：")
                && asrContext.Contains("易混专名："),
                $"互补 AsrContext 组装异常或超长：{asrContext}");
        });

        // =====================================================================
        // PHASE 3: Post-Delivery Anchor Readback, Retry Learning & HabitProfile
        // =====================================================================
        await test("v3.0 Phase 3: 上屏后10s锚点（不改字0回读、改字进入L2试用、跨会话印证晋升L1自动纠错、删除永久抑制）", async () =>
        {
            TextDelivery.Reset();
            TextDelivery.DirectMode = "Sent";
            await using var h = await PttHarness.CreateAsync();
            await using var ptt = new PushToTalkService(h.App);
            await ptt.InitializeAsync();
            var completions = System.Threading.Channels.Channel.CreateUnbounded<VoiceTurnCompletion>();
            ptt.TurnCompleted += c => completions.Writer.TryWrite(c);

            // Turn 1: No edit after delivery -> 0 ReadAnchorAsync calls!
            var t1 = h.EnqueueTurn("今天测试磁钢度参数");
            long t1Down = Environment.TickCount64 - 1000;
            PhysicalHook.Latest!.Emit("down", t1Down);
            var cap1 = await t1.Capture.Task.WaitAsync(Budget);
            await cap1.Started.Task.WaitAsync(Budget);
            await cap1.EmitVoiceAsync();
            await t1.Socket.FirstPcm.Task.WaitAsync(Budget);
            PhysicalHook.Latest.Emit("up", t1Down + 500);
            var res1 = await completions.Reader.ReadAsync().AsTask().WaitAsync(Budget);
            Check(res1.DeliveryState == "Sent" && TextDelivery.AnchorReads == 0, "未改字时不应产生任何跨进程锚点回读");

            // Turn 2: User presses Backspace after delivery and edits "磁钢度" -> "磁刚度" -> enters L2 AutoTrial!
            var t2 = h.EnqueueTurn("今天讨论磁钢度的曲线");
            long t2Down = Environment.TickCount64 - 1000;
            PhysicalHook.Latest.Emit("down", t2Down);
            var cap2 = await t2.Capture.Task.WaitAsync(Budget);
            await cap2.Started.Task.WaitAsync(Budget);
            await cap2.EmitVoiceAsync();
            await t2.Socket.FirstPcm.Task.WaitAsync(Budget);
            PhysicalHook.Latest.Emit("up", t2Down + 500);
            var res2 = await completions.Reader.ReadAsync().AsTask().WaitAsync(Budget);
            Check(res2.DeliveryState == "Sent");

            TextDelivery.AnchorText = "前缀笔记：今天讨论磁刚度的曲线";
            PhysicalHook.Latest.EmitKey(0x08 /* VK_BACK */, at: Environment.TickCount64);
            // Wait for the 1.2s settle watchdog to fire exactly one ReadAnchorAsync and persist L2 trial term.
            var deadline = Stopwatch.StartNew();
            while (TextDelivery.AnchorReads == 0 && deadline.Elapsed < TimeSpan.FromSeconds(4))
                await Task.Delay(50);
            Check(TextDelivery.AnchorReads == 1, $"停手后应只触发 1 次局部回读，实际 {TextDelivery.AnchorReads}");

            while (!h.App.Terms.Any(t => t.Text == "磁刚度") && deadline.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(50);
            var trialTerm = h.App.Terms.Single(t => t.Text == "磁刚度");
            Check(trialTerm.Origin == "AutoTrial" && trialTerm.TierLabel == "L2 试用沙箱",
                $"首次原地改字应进入 L2 试用沙箱，实际 {trialTerm.Origin}/{trialTerm.TierLabel}");
            Check((await h.App.Repository.ActiveCorrectionTermsAsync("default")).Count == 0,
                "单次改字尚未跨会话印证前不应直接开启自动替换");

            // Session 2 corroboration -> promotes to L1 AutoPromoted + enables revocable automatic replacement!
            bool promoted = await h.App.ObservePostDeliveryAnchorAsync("second-session-id", "再次检查磁钢度的稳定", "再次检查磁刚度的稳定");
            Check(promoted);
            var promotedTerm = h.App.Terms.Single(t => t.Text == "磁刚度");
            Check(promotedTerm.Origin == "AutoPromoted" && promotedTerm.TierLabel == "L1 核心",
                $"第 2 次跨会话印证应晋升 L1 核心，实际 {promotedTerm.Origin}/{promotedTerm.TierLabel}");
            Check((await h.App.Repository.ActiveCorrectionTermsAsync("default")).Any(t => t.Text == "磁刚度" && t.Alias == "磁钢度"),
                "晋升 L1 后应启用可撤销自动纠错映射");

            // Large rewrite / unmatched anchor window must safely return false without polluting terms.
            Check(!await h.App.ObservePostDeliveryAnchorAsync("rewrite-sess", "原本的一句话", "完全重写成毫不相干的另一段长文章内容"));

            // Deleting the auto-learned term adds permanent suppression so future edits never resurrect it!
            await h.App.DeleteTermAsync(promotedTerm);
            await h.App.ObservePostDeliveryAnchorAsync("third-session-id", "第三次测试磁钢度的参数", "第三次测试磁刚度的参数");
            Check(h.App.Terms.All(t => t.Text != "磁刚度"), "用户删除词条后应永久抑制，不再自动复活");
        });

        await test("v3.0 Phase 3: 自绘窗口8秒内Ctrl+Z/退格撤回后紧邻重说自动对比提取纠错", async () =>
        {
            TextDelivery.Reset();
            TextDelivery.DirectMode = "Sent";
            await using var h = await PttHarness.CreateAsync();
            await using var ptt = new PushToTalkService(h.App);
            await ptt.InitializeAsync();
            var completions = System.Threading.Channels.Channel.CreateUnbounded<VoiceTurnCompletion>();
            ptt.TurnCompleted += c => completions.Writer.TryWrite(c);

            // First turn delivers misrecognized "法拉第杯束流记"
            var t1 = h.EnqueueTurn("读取法拉第杯束流记数据");
            long d1 = Environment.TickCount64 - 1000;
            PhysicalHook.Latest!.Emit("down", d1);
            var c1 = await t1.Capture.Task.WaitAsync(Budget);
            await c1.Started.Task.WaitAsync(Budget);
            await c1.EmitVoiceAsync();
            await t1.Socket.FirstPcm.Task.WaitAsync(Budget);
            PhysicalHook.Latest.Emit("up", d1 + 500);
            await completions.Reader.ReadAsync().AsTask().WaitAsync(Budget);

            // User immediately hits Ctrl+Z (Undo) in black-box canvas window (AnchorText is null!) and re-dictates within 8s!
            PhysicalHook.Latest.EmitKey(0x5A /* Z */, ctrlHeld: true, at: Environment.TickCount64);
            var t2 = h.EnqueueTurn("读取法拉第杯束流计数据");
            long d2 = Environment.TickCount64;
            PhysicalHook.Latest.Emit("down", d2 - 600);
            var c2 = await t2.Capture.Task.WaitAsync(Budget);
            await c2.Started.Task.WaitAsync(Budget);
            await c2.EmitVoiceAsync();
            await t2.Socket.FirstPcm.Task.WaitAsync(Budget);
            PhysicalHook.Latest.Emit("up", d2);
            await completions.Reader.ReadAsync().AsTask().WaitAsync(Budget);

            var sw = Stopwatch.StartNew();
            while (!h.App.Terms.Any(t => t.Text.Contains("束流计")) && sw.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(30);
            Check(TextDelivery.AnchorReads == 0, "撤回重说学习不应依赖 UIA 文本回读");
            Check(h.App.Terms.Any(t => t.Text.Contains("束流计") && t.Origin == "AutoTrial"),
                $"撤回重说未提取出『束流计』试用词：{JsonSerializer.Serialize(h.App.Terms)}");
        });

        await test("v3.0 Phase 3: UserHabitProfile(<4KB, 30天衰减)自适应句末句号、中英空格(排除20ms/100mA/4H-SiC)与口头禅瞬时清理", async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var profile = new UserHabitProfile { UpdatedAt = now };

            // 1. User repeatedly removes trailing period on 15-rune medium single-clause utterances -> threshold expands to 26.
            for (int i = 0; i < 5; i++)
                profile = profile.ObserveEdit("今天下午我们一起核对束流光学参数。", "今天下午我们一起核对束流光学参数", now.AddMinutes(i));
            Check(profile.EffectiveMaxOmitRunes(now.AddMinutes(10)) == 26);
            Check(SmartPunctuation.Format("今天下午我们一起核对束流光学参数。", habit: profile) == "今天下午我们一起核对束流光学参数",
                "SmartPunctuation 未应用习惯画像扩展后的去句号阈值");

            // 35 days later (>1 half-life), a strong opposite habit smoothly adapts back!
            var future = now.AddDays(60);
            for (int i = 0; i < 4; i++)
                profile = profile.ObserveEdit("收到马上处理", "收到马上处理。", future.AddMinutes(i));
            Check(profile.EffectiveMaxOmitRunes(future.AddMinutes(5)) == 0);
            Check(SmartPunctuation.Format("收到马上处理。", habit: profile) == "收到马上处理。",
                "用户偏好保留短句句号时不应再删句号");

            // 2. CJK-Latin spacing preference (PreferSpace) must exclude attached units/codes like 20ms, 100mA, 4H-SiC, A股.
            for (int i = 0; i < 6; i++)
                profile = profile.ObserveEdit("请调用DeepSeek接口测试Python脚本", "请调用 DeepSeek 接口测试 Python 脚本", future.AddMinutes(10 + i));
            Check(profile.GetSpacingPreference(future.AddMinutes(20)) == CjkLatinSpacingPreference.PreferSpace);
            string formatted = profile.ApplySpacing("在4H-SiC靶室测试DeepSeek控制100mA束流，延迟20ms，关注A股行情", [], future.AddMinutes(20));
            Check(formatted.Contains("测试 DeepSeek 控制")
                && formatted.Contains("4H-SiC靶室")
                && formatted.Contains("100mA束流")
                && formatted.Contains("延迟20ms")
                && formatted.Contains("A股行情"),
                $"中英空格排版破坏了紧贴量纲或型号：{formatted}");

            // 3. Personal whitelisted starter filler ("那个，") instant <1ms DeterministicClean + block + <4KB cap.
            for (int i = 0; i < 3; i++)
                profile = profile.ObserveEdit("那个，我们先把真空阀门打开。", "我们先把真空阀门打开。", future.AddMinutes(30 + i));
            Check(profile.ActiveStarterFillers(future.AddMinutes(35)).Contains("那个，"));
            var sw = Stopwatch.StartNew();
            string cleaned = PolishRules.DeterministicClean("那个，我们先把真空阀门打开。", [], habit: profile);
            sw.Stop();
            Check(cleaned == "我们先把真空阀门打开。" && sw.Elapsed.TotalMilliseconds < 5.0,
                $"本地口头禅瞬时清理未生效：{cleaned}");

            var blocked = profile.BlockFiller("那个，", future.AddMinutes(36));
            Check(!blocked.ActiveStarterFillers().Contains("那个，")
                && PolishRules.DeterministicClean("那个，我们先把真空阀门打开。", [], habit: blocked) == "那个，我们先把真空阀门打开。",
                "屏蔽口头禅后仍被自动删除");

            int bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(profile, JsonCodec.Options));
            Check(bytes < 4096, $"UserHabitProfile 序列化体积应恒定 < 4KB，实际 {bytes} 字节");
        });

        // =====================================================================
        // PHASE 4: Pre-release 3.0.0-alpha.2 Version & Update Channel Isolation
        // =====================================================================
        await test("v3.0 Phase 4: 3.0.0-alpha.2预发布版本号展示、正式版隔离保护与3.0.0正式版平滑升级路径", () =>
        {
            Check(!AppController.DisplayVersion.Contains('+')
                && System.Text.RegularExpressions.Regex.IsMatch(AppController.DisplayVersion, @"^\d+\.\d+\.\d+(?:-(?:alpha|beta|rc)\.\d+)?$"),
                $"程序集展示版本格式异常或残留构建哈希：{AppController.DisplayVersion}");
            var surrogateAligned = PostDeliveryLearning.AlignAnchorWindow("𠀀𠀁测试磁钢度𠀂𠀃", "前缀𠀀𠀁测试磁刚度𠀂𠀃后缀");
            Check(surrogateAligned is { EditedSpan: "𠀀𠀁测试磁刚度𠀂𠀃" }, "UTF-16 代理对边界对齐不应截断半个字符");

            static string ReleaseJson(string tag, bool prerelease) => JsonSerializer.Serialize(new
            {
                tag_name = tag,
                prerelease,
                draft = false,
                assets = new object[]
                {
                    new { name = $"VoiceInput-Setup-{tag.TrimStart('v')}.exe", state = "uploaded", size = 1024, browser_download_url = $"https://github.com/{GitHubUpdates.Repository}/releases/download/{tag}/VoiceInput-Setup-{tag.TrimStart('v')}.exe" },
                    new { name = $"VoiceInput-Portable-x64-{tag.TrimStart('v')}.zip", state = "uploaded", size = 1024, browser_download_url = $"https://github.com/{GitHubUpdates.Repository}/releases/download/{tag}/VoiceInput-Portable-x64-{tag.TrimStart('v')}.zip" },
                    new { name = "SHA256SUMS.txt", state = "uploaded", size = 128, browser_download_url = $"https://github.com/{GitHubUpdates.Repository}/releases/download/{tag}/SHA256SUMS.txt" }
                }
            });

            // 1. Stable 2.8.1 users MUST NOT receive 3.0.0-alpha.2 pre-release updates.
            Check(GitHubUpdates.ParseRelease(ReleaseJson("v3.0.0-alpha.2", prerelease: true), new Version(2, 8, 1), currentIsPrerelease: false) == null,
                "正式版 2.8.1 不应收到 3.0.0-alpha.2 预发布推送");

            // 2. 3.0.0-alpha.2 users MUST upgrade cleanly when stable v3.0.0 is published!
            var upgradeToStable = GitHubUpdates.ParseRelease(ReleaseJson("v3.0.0", prerelease: false), new Version(3, 0, 0), currentIsPrerelease: true);
            Check(upgradeToStable != null && upgradeToStable.Version == new Version(3, 0, 0),
                "3.0.0-alpha.2 预发布用户应能自动升级到 v3.0.0 正式版");

            // 3. 3.0.0-alpha.2 users MUST NOT downgrade to older stable v2.8.1 (`Latest` while alpha is in testing).
            Check(GitHubUpdates.ParseRelease(ReleaseJson("v2.8.1", prerelease: false), new Version(3, 0, 0), currentIsPrerelease: true) == null,
                "3.0.0-alpha.2 不应向旧正式版 v2.8.1 降级");

            // 4. Stable 3.0.0 users (`currentIsPrerelease: false`) do not re-install stable v3.0.0.
            Check(GitHubUpdates.ParseRelease(ReleaseJson("v3.0.0", prerelease: false), new Version(3, 0, 0), currentIsPrerelease: false) == null,
                "已是 v3.0.0 正式版时不应重复提示升级同版本");
            return Task.CompletedTask;
        });
    }
}
