using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RealtimeTranscription.Core;
using RealtimeTranscription.Infrastructure;

internal static class UpdateRegression
{
    private static void Check(bool value, string message = "更新断言失败") { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("应拒绝：" + typeof(T).Name); }
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("MZ installer fixture (not executable)");
    private static string Hash => Convert.ToHexString(SHA256.HashData(Payload));
    private static string Metadata(string tag = "v2.2.1", bool prerelease = false, bool draft = false, string? url = null, string? digest = null, long? size = null)
    {
        string name = $"VoiceInput-Setup-{tag.TrimStart('v')}.exe", portable = $"VoiceInput-Portable-x64-{tag.TrimStart('v')}.zip";
        object Asset(string n, long length, string? hash) => new { name = n, state = "uploaded", size = length, digest = hash, browser_download_url = url ?? $"https://github.com/{GitHubUpdates.Repository}/releases/download/{tag}/{n}" };
        return JsonSerializer.Serialize(new { tag_name = tag, prerelease, draft, assets = new[] { Asset(name, size ?? Payload.Length, digest), Asset(portable, size ?? Payload.Length, digest), Asset("SHA256SUMS.txt", 100, null) } });
    }
    private static GitHubRelease Release() => GitHubUpdates.ParseRelease(Metadata(digest: "sha256:" + Hash.ToLowerInvariant()), new(2, 2, 0))!;
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.Headers.Authorization == null && request.Headers.UserAgent.Count > 0, "更新请求携带身份信息或缺少 UA");
            return response(request, token);
        }
    }
    private static GitHubUpdates Client(Func<HttpRequestMessage, HttpResponseMessage> response) => new(new Handler((r, _) => Task.FromResult(response(r))));
    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static string Sums => $"\uFEFF{Hash}  {Release().PackageName}\r\n";
    private static readonly string[] PortableFiles = ["VoiceInput.exe", "README.txt", "LICENSE.txt", "app/RealtimeTranscription.exe", "app/Assets/AppIcon.ico", "licenses/NOTICE.md"];
    private static void WritePortable(string root, string marker, IEnumerable<string>? files = null)
    {
        foreach (string file in files ?? PortableFiles)
        {
            string path = Path.Combine(root, file); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, marker + ":" + file);
        }
    }
    private static async Task<DownloadedUpdate> PortablePackage(string directory, Action<ZipArchive> fill)
    {
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) fill(zip);
        byte[] bytes = await File.ReadAllBytesAsync(path); string hash = Convert.ToHexString(SHA256.HashData(bytes));
        var release = GitHubUpdates.ParseRelease(Metadata(size: bytes.Length), new(2, 2, 0), portable: true)!;
        return new(release, path, hash);
    }
    private static void AddEntries(ZipArchive zip, string prefix, string marker, IEnumerable<string>? files = null)
    {
        foreach (string file in files ?? PortableFiles)
        {
            using var writer = new StreamWriter(zip.CreateEntry(prefix + file).Open());
            writer.Write(marker + ":" + file);
        }
    }
    private static string Read(string root, string file) => File.ReadAllText(Path.Combine(root, file));
    private static async Task InDirectory(Func<string, Task> action)
    {
        string directory = Path.Combine(Path.GetTempPath(), "VoiceInputUpdateTests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try { await action(directory); } finally { Directory.Delete(directory, true); }
    }
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("更新：数值版本比较、同版和降级不更新", () =>
        {
            foreach (string tag in new[] { "v2.2.0", "v2.1.99", "v1.99.99" }) Check(GitHubUpdates.ParseRelease(Metadata(tag), new(2, 2, 0, 0)) == null);
            Check(GitHubUpdates.ParseRelease(Metadata("v2.10.0"), new(2, 9, 9))?.Version == new Version(2, 10, 0));
            return Task.CompletedTask;
        });
        await test("更新：拒绝预览、草稿和不规范标签", () =>
        {
            Check(GitHubUpdates.ParseRelease(Metadata(prerelease: true), new(2, 2, 0)) == null);
            Check(GitHubUpdates.ParseRelease(Metadata(draft: true), new(2, 2, 0)) == null);
            foreach (string tag in new[] { "v2.2.1-beta", "2.2.1", "v02.2.1", "v2.2.1.0", "v2.2.1\n", "v999999999999.0.0", "../x" }) Check(GitHubUpdates.ParseTag(tag) == null, tag);
            return Task.CompletedTask;
        });
        await test("更新：缺失或重复资源、错误仓库及大小均拒绝", async () =>
        {
            foreach (string metadata in new[] { Metadata(url: "https://evil.example/setup.exe"), Metadata(size: 0), Metadata(size: GitHubUpdates.MaximumPackageBytes + 1), Metadata(digest: "md5:bad"), Metadata().Replace("SHA256SUMS.txt", "other.txt"), Metadata().Replace("uploaded", "new") })
                await Reject<InvalidDataException>(() => Task.FromResult(GitHubUpdates.ParseRelease(metadata, new(2, 2, 0))));
            var root = System.Text.Json.Nodes.JsonNode.Parse(Metadata())!; var assets = root["assets"]!.AsArray(); assets.Add(assets[0]!.DeepClone());
            await Reject<InvalidDataException>(() => Task.FromResult(GitHubUpdates.ParseRelease(root.ToJsonString(), new(2, 2, 0))));
        });
        await test("更新：固定 GitHub 接口、无正式版与限流", async () =>
        {
            using var client = Client(r => { Check(r.RequestUri!.AbsoluteUri == GitHubUpdates.LatestUrl); return Ok(Metadata()); });
            Check((await client.CheckAsync(new(2, 2, 0), CancellationToken.None))?.Tag == "v2.2.1");
            using var missing = Client(_ => new(HttpStatusCode.NotFound)); Check(await missing.CheckAsync(new(2, 2, 0), CancellationToken.None) == null);
            using var limited = Client(_ => new(HttpStatusCode.Forbidden)); await Reject<HttpRequestException>(() => limited.CheckAsync(new(2, 2, 0), CancellationToken.None));
        });
        await test("更新：下载通过大小与双摘要校验后才能交给安装器", () => InDirectory(async directory =>
        {
            using var client = Client(r => r.RequestUri!.AbsolutePath.EndsWith(".txt") ? Ok(Sums) : Bytes(Payload));
            var update = await client.DownloadAsync(Release(), directory, null, CancellationToken.None);
            Check(File.ReadAllBytes(update.Path).SequenceEqual(Payload)); Check(!Directory.GetFiles(directory, "*.part").Any());
            await using (var verified = await GitHubUpdates.OpenVerifiedAsync(update, CancellationToken.None)) Check(verified.Length == Payload.Length);
            File.WriteAllBytes(update.Path, new byte[Payload.Length]);
            await Reject<InvalidDataException>(() => GitHubUpdates.OpenVerifiedAsync(update, CancellationToken.None));
        }));
        await test("更新：重启复用重新校验过的安装包，损坏缓存重新下载", () => InDirectory(async directory =>
        {
            int downloads = 0;
            using var client = Client(r => { if (r.RequestUri!.AbsolutePath.EndsWith(".txt")) return Ok(Sums); downloads++; return Bytes(Payload); });
            var update = await client.DownloadAsync(Release(), directory, null, CancellationToken.None);
            await client.DownloadAsync(Release(), directory, null, CancellationToken.None); Check(downloads == 1);
            File.WriteAllBytes(update.Path, new byte[Payload.Length]);
            await client.DownloadAsync(Release(), directory, null, CancellationToken.None); Check(downloads == 2);
        }));
        await test("更新：流传输中取消删除半包、不生成安装包", () => InDirectory(async directory =>
        {
            byte[] large = new byte[200000]; string hash = Convert.ToHexString(SHA256.HashData(large));
            var release = Release() with { Size = large.Length, Digest = hash };
            using var cancellation = new CancellationTokenSource();
            using var client = Client(r => r.RequestUri!.AbsolutePath.EndsWith(".txt") ? Ok($"{hash}  {release.PackageName}\n") : Bytes(large));
            await Reject<OperationCanceledException>(() => client.DownloadAsync(release, directory, new ImmediateProgress<double>(_ => cancellation.Cancel()), cancellation.Token));
            Check(Directory.GetFiles(directory).Length == 0);
        }));
        await test("更新：损坏、截断与过大下载清理临时文件", () => InDirectory(async directory =>
        {
            foreach (var payload in new[] { new byte[Payload.Length], Payload[..^1], Payload.Concat(new byte[] { 0 }).ToArray() })
            {
                using var client = Client(r => r.RequestUri!.AbsolutePath.EndsWith(".txt") ? Ok(Sums) : Bytes(payload));
                await Reject<InvalidDataException>(() => client.DownloadAsync(Release(), directory, null, CancellationToken.None));
                Check(Directory.GetFiles(directory).Length == 0);
            }
        }));
        await test("更新：校验清单缺失、重复或摘要冲突时不下载安装包", () => InDirectory(async directory =>
        {
            foreach (string sums in new[] { "", Sums + Sums.TrimStart('\uFEFF'), Sums.Replace(Hash, new string('0', 64)) })
            {
                int installers = 0;
                using var client = Client(r => { if (!r.RequestUri!.AbsolutePath.EndsWith(".txt")) installers++; return Ok(sums); });
                await Reject<InvalidDataException>(() => client.DownloadAsync(Release(), directory, null, CancellationToken.None));
                Check(installers == 0 && Directory.GetFiles(directory).Length == 0);
            }
        }));
        await test("更新：仅接受 GitHub HTTPS 资源重定向", () => InDirectory(async directory =>
        {
            foreach (string target in new[] { "http://github.com/file", "https://evil.example/file", "https://github.com.evil.example/file", "https://user@github.com/file", "https://github.com:444/file" })
            {
                using var client = Client(_ => { var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new(target); return response; });
                await Reject<InvalidDataException>(() => client.DownloadAsync(Release(), directory, null, CancellationToken.None));
            }
            using var allowed = Client(r =>
            {
                if (r.RequestUri!.AbsolutePath.EndsWith(".txt")) return Ok(Sums);
                if (r.RequestUri.Host == "release-assets.githubusercontent.com") return Bytes(Payload);
                var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new("https://release-assets.githubusercontent.com/fixture"); return response;
            });
            Check(File.Exists((await allowed.DownloadAsync(Release(), directory, null, CancellationToken.None)).Path));
        }));
        await test("更新：检查和下载可取消且不会留下可执行的半包", () => InDirectory(async directory =>
        {
            using var cancellation = new CancellationTokenSource();
            using var client = new GitHubUpdates(new Handler(async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith(".txt")) return Ok(Sums);
                cancellation.Cancel(); await Task.Delay(Timeout.Infinite, token); return Bytes(Payload);
            }));
            await Reject<OperationCanceledException>(() => client.DownloadAsync(Release(), directory, null, cancellation.Token));
            Check(Directory.GetFiles(directory).Length == 0);
            await Reject<OperationCanceledException>(() => client.CheckAsync(new(2, 2, 0), cancellation.Token));
        }));
        await test("更新：超大元信息与重定向循环有界", async () =>
        {
            using var huge = Client(_ => Ok(new string('x', 2 * 1024 * 1024 + 1)));
            await Reject<InvalidDataException>(() => huge.CheckAsync(new(2, 2, 0), CancellationToken.None));
            int calls = 0;
            using var loop = Client(_ => { calls++; var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new("https://github.com/loop"); return response; });
            await Reject<InvalidDataException>(() => loop.CheckAsync(new(2, 2, 0), CancellationToken.None)); Check(calls == 6);
        });
        await test("更新：便携版选择便携包，安装版选择安装包", () =>
        {
            var installed = GitHubUpdates.ParseRelease(Metadata(), new(2, 2, 0))!; var portable = GitHubUpdates.ParseRelease(Metadata(), new(2, 2, 0), portable: true)!;
            Check(installed.PackageName == "VoiceInput-Setup-2.2.1.exe" && !installed.Portable);
            Check(portable.PackageName == "VoiceInput-Portable-x64-2.2.1.zip" && portable.Portable && portable.PackageUrl.AbsoluteUri.EndsWith("/v2.2.1/VoiceInput-Portable-x64-2.2.1.zip"));
            var args = PortableUpdate.HelperArguments(42, "C:/VoiceInput", false);
            Check(PortableUpdate.IsApply(args) && args.Length == 4 && args[1] == "42" && args[3] == "0" && !PortableUpdate.IsApply(["--startup"]));
            return Task.CompletedTask;
        });
        await test("更新：便携版原地替换程序文件、保留其他文件并清理备份", () => InDirectory(async directory =>
        {
            string target = Path.Combine(directory, "Portable Copy 便携"); WritePortable(target, "old");
            File.WriteAllText(Path.Combine(target, "app", "stale.dll"), "stale"); File.WriteAllText(Path.Combine(target, "我的笔记.txt"), "keep");
            var update = await PortablePackage(directory, zip => AddEntries(zip, "", "new"));
            string staging = await PortableUpdate.StageAsync(update, Path.Combine(directory, "updates"), CancellationToken.None);
            Check(PortableUpdate.IsRoot(staging) && Read(staging, "app/RealtimeTranscription.exe") == "new:app/RealtimeTranscription.exe");
            PortableUpdate.Apply(staging, target);
            foreach (string file in PortableFiles) Check(Read(target, file) == "new:" + file, file);
            Check(!File.Exists(Path.Combine(target, "app", "stale.dll")) && Read(target, "我的笔记.txt") == "keep");
            Check(!Directory.EnumerateDirectories(target, ".update-backup-*").Any());
            PortableUpdate.Cleanup(Path.Combine(directory, "updates"), target); Check(!Directory.Exists(staging));
        }));
        await test("更新：便携版替换中途失败时恢复原文件", () => InDirectory(async directory =>
        {
            string target = Path.Combine(directory, "target"), staging = Path.Combine(directory, "staging");
            WritePortable(target, "old"); WritePortable(staging, "new", PortableFiles.Where(x => !x.StartsWith("licenses/")));
            await Reject<IOException>(() => Task.Run(() => PortableUpdate.Apply(staging, target)));
            foreach (string file in PortableFiles) Check(Read(target, file) == "old:" + file, file);
            Check(!Directory.EnumerateDirectories(target, ".update-backup-*").Any());
        }));
        await test("更新：便携包结构异常或已被修改时拒绝解压", () => InDirectory(async directory =>
        {
            string updates = Path.Combine(directory, "updates");
            var wrapped = await PortablePackage(directory, zip => AddEntries(zip, "VoiceInput/", "new"));
            await Reject<InvalidDataException>(() => PortableUpdate.StageAsync(wrapped, updates, CancellationToken.None));
            var extra = await PortablePackage(directory, zip => { AddEntries(zip, "", "new"); AddEntries(zip, "", "new", ["autorun.inf"]); });
            await Reject<InvalidDataException>(() => PortableUpdate.StageAsync(extra, updates, CancellationToken.None));
            var changed = await PortablePackage(directory, zip => AddEntries(zip, "", "new"));
            await File.AppendAllTextAsync(changed.Path, "x");
            await Reject<InvalidDataException>(() => PortableUpdate.StageAsync(changed, updates, CancellationToken.None));
            Check(!Directory.Exists(updates) || !Directory.EnumerateFileSystemEntries(updates).Any());
            await Reject<InvalidOperationException>(() => PortableUpdate.StageAsync(changed with { Release = changed.Release with { Portable = false } }, updates, CancellationToken.None));
        }));
        await test("更新：设置兼容旧配置、保存后重启保留", async () =>
        {
            var old = JsonSerializer.Deserialize<AppSettings>("{}", JsonCodec.Options)!;
            Check(old.AutoCheckUpdates && old.AutoDownloadUpdates && old.AutoInstallUpdates);
            await using var fixture = await ControllerFixture.Create();
            await fixture.App.SaveSettingsAsync(fixture.App.Settings with { AutoCheckUpdates = false, AutoDownloadUpdates = false, AutoInstallUpdates = false }, fixture.App.Keys);
            await fixture.Reopen(); Check(!fixture.App.Settings.AutoCheckUpdates && !fixture.App.Settings.AutoDownloadUpdates && !fixture.App.Settings.AutoInstallUpdates);
        });
        await test("更新：保存失败禁止退出安装、恢复后持久化再放行", async () =>
        {
            await using var fixture = await ControllerFixture.Create(); var source = await fixture.Seed("更新前内容。"); await fixture.App.LoadSessionAsync(source.Session);
            fixture.Protector.Fail = j => j.TryGetProperty("finalText", out var text) && text.GetString() == "更新前修订。";
            await fixture.App.EditAsync(source.Segment.Id, "更新前修订。"); await fixture.App.Repository.BarrierAsync(); await fixture.App.SnapshotAsync();
            await Reject<InvalidOperationException>(() => fixture.App.PrepareUpdateAsync());
            fixture.Protector.Fail = null; await fixture.App.PrepareUpdateAsync();
            Check((await fixture.App.Repository.LoadSessionAsync(source.Session.Id))!.Segments.Single().FinalText == "更新前修订。");
        });
        await test("更新：3.0.0 零点击无感升级策略（托盘即装、听写保护期、窗口焦点门控与断网退避）", () =>
        {
            var readyInTray = new AutoUpdateSnapshot(
                AutoInstallEnabled: true,
                UpdateSupported: true,
                HasDownloadedUpdate: true,
                UpdateBusy: false,
                UpdateInstalling: false,
                AutoInstallPaused: false,
                AutoInstallFailedBefore: false,
                ShuttingDown: false,
                ManagementBusy: false,
                VoiceTurnActive: false,
                TrayMenuOpen: false,
                HasUnsavedSettings: false,
                WindowVisible: false,
                WindowMinimized: false,
                WindowForeground: false,
                SinceLastVoiceActivity: null,
                SinceWindowUnfocused: TimeSpan.Zero,
                SystemInputIdle: TimeSpan.Zero);

            // Hidden in tray: installs immediately even while the user is actively typing/moving the mouse elsewhere.
            Check(AutoUpdatePolicy.CanAutoInstall(readyInTray), "托盘驻留时不应等待全系统键鼠空闲");

            // Minimized window: also treated as non-intrusive background state.
            Check(AutoUpdatePolicy.CanAutoInstall(readyInTray with { WindowVisible = true, WindowMinimized = true }), "最小化窗口应允许后台无感更新");

            // Unfocused background window: waits 30s after losing focus, then upgrades quietly.
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { WindowVisible = true, SinceWindowUnfocused = TimeSpan.FromSeconds(10) }), "刚切走焦点不足30秒不应立即重启");
            Check(AutoUpdatePolicy.CanAutoInstall(readyInTray with { WindowVisible = true, SinceWindowUnfocused = TimeSpan.FromSeconds(30) }), "后台非焦点满30秒应允许无感更新");

            // Foreground window: only upgrades automatically if user walked away (>= 2 minutes input idle).
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { WindowVisible = true, WindowForeground = true, SystemInputIdle = TimeSpan.FromSeconds(30) }), "前台活动窗口不应突然退出");
            Check(AutoUpdatePolicy.CanAutoInstall(readyInTray with { WindowVisible = true, WindowForeground = true, SystemInputIdle = TimeSpan.FromMinutes(2) }), "前台长期无操作应允许自动更新");

            // Voice turn and 15-second post-dictation edit/retry learning protection window.
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { VoiceTurnActive = true }), "听写进行中严禁重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { ManagementBusy = true }), "管理或收尾操作进行中严禁重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { SinceLastVoiceActivity = TimeSpan.FromSeconds(8) }), "上屏后15秒学习保护期内不应重启");
            Check(AutoUpdatePolicy.CanAutoInstall(readyInTray with { SinceLastVoiceActivity = TimeSpan.FromSeconds(15) }), "上屏满15秒后应立即放行无感更新");

            // Safety gates: unsaved settings, open tray menu, prior rollback failure, paused or disabled.
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { HasUnsavedSettings = true }), "存在未保存设置时不应重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { TrayMenuOpen = true }), "托盘菜单打开时不应重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { AutoInstallFailedBefore = true }), "上次自动安装失败回退后不应循环重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { AutoInstallPaused = true }), "暂停自动更新后不应自动重启");
            Check(!AutoUpdatePolicy.CanAutoInstall(readyInTray with { AutoInstallEnabled = false }), "关闭自动安装开关后不应自动重启");

            // Exponential backoff schedule on transient network failures.
            Check(AutoUpdatePolicy.NextCheckDelay(0) == TimeSpan.FromHours(2));
            Check(AutoUpdatePolicy.NextCheckDelay(1) == TimeSpan.FromMinutes(1));
            Check(AutoUpdatePolicy.NextCheckDelay(2) == TimeSpan.FromMinutes(5));
            Check(AutoUpdatePolicy.NextCheckDelay(3) == TimeSpan.FromMinutes(15));
            Check(AutoUpdatePolicy.NextCheckDelay(4) == TimeSpan.FromMinutes(30));
            Check(AutoUpdatePolicy.NextCheckDelay(5) == TimeSpan.FromHours(1));
            Check(AutoUpdatePolicy.NextCheckDelay(12) == TimeSpan.FromHours(1));

            // Both 2.8.1 stable and 3.0.0-alpha.2 prerelease accept v3.0.0 formal release; 3.0.0 stable itself is up to date.
            string v300 = Metadata("v3.0.0");
            Check(GitHubUpdates.ParseRelease(v300, new(2, 8, 1, 0), currentIsPrerelease: false)?.Tag == "v3.0.0", "2.8.1 应能检测到 v3.0.0");
            Check(GitHubUpdates.ParseRelease(v300, new(3, 0, 0, 0), currentIsPrerelease: true)?.Tag == "v3.0.0", "3.0.0-alpha.2 应能升级至 v3.0.0 正式版");
            Check(GitHubUpdates.ParseRelease(v300, new(3, 0, 0, 0), currentIsPrerelease: false) == null, "3.0.0 正式版不应重复提示 v3.0.0");
            return Task.CompletedTask;
        });
        await test("更新：预发布版升级期间保留同基线正式版安装包，正式版启动后自动清理旧包", () => InDirectory(directory =>
        {
            string updates = Path.Combine(directory, "updates");
            Directory.CreateDirectory(updates);
            string[] files =
            [
                "VoiceInput-Setup-2.8.1.exe",
                "VoiceInput-Setup-3.0.0-alpha.2.exe",
                "VoiceInput-Setup-3.0.0.exe",
                "VoiceInput-Portable-x64-3.0.0.zip",
                "VoiceInput-Setup-3.0.1.exe",
                "VoiceInput-Setup-3.0.0.exe.1234.part"
            ];
            foreach (string f in files) File.WriteAllText(Path.Combine(updates, f), "pkg");

            // While still running 3.0.0-alpha.2 (AssemblyVersion 3.0.0.0, currentIsPrerelease: true), keep downloaded 3.0.0 packages.
            PortableUpdate.Cleanup(updates, null, new Version(3, 0, 0, 0), currentIsPrerelease: true);
            Check(!File.Exists(Path.Combine(updates, "VoiceInput-Setup-2.8.1.exe")), "旧版 2.8.1 安装包应被清理");
            Check(!File.Exists(Path.Combine(updates, "VoiceInput-Setup-3.0.0.exe.1234.part")), "未完成 .part 文件应被清理");
            Check(File.Exists(Path.Combine(updates, "VoiceInput-Setup-3.0.0.exe")) && File.Exists(Path.Combine(updates, "VoiceInput-Portable-x64-3.0.0.zip")),
                "预发布版不应误删刚下载的 3.0.0 正式版更新包");

            // Once 3.0.0 formal release is running (currentIsPrerelease: false), clean up 3.0.0 and 3.0.0-alpha.2 packages, keep 3.0.1.
            PortableUpdate.Cleanup(updates, null, new Version(3, 0, 0, 0), currentIsPrerelease: false);
            Check(!File.Exists(Path.Combine(updates, "VoiceInput-Setup-3.0.0.exe")) &&
                  !File.Exists(Path.Combine(updates, "VoiceInput-Portable-x64-3.0.0.zip")) &&
                  !File.Exists(Path.Combine(updates, "VoiceInput-Setup-3.0.0-alpha.2.exe")), "3.0.0 正式版启动后应清理同版本及预发布安装包");
            Check(File.Exists(Path.Combine(updates, "VoiceInput-Setup-3.0.1.exe")), "更新版本 3.0.1 的包应保留");
            return Task.CompletedTask;
        }));
        await test("更新：3.0.0 SchemaVersion 5 覆写关闭智能标点、轻量润色与优先快速上屏，升级后手动重开可持久化", () => InDirectory(directory =>
        {
            // 1. Fresh install defaults.
            var fresh = new AppSettings();
            Check(fresh.SchemaVersion == 5 && !fresh.SmartPunctuationEnabled && !fresh.PolishEnabled && !fresh.PreferFastDelivery,
                "3.0.0 新装默认必须关闭智能标点、轻量润色和优先快速上屏");
            var store = new SettingsStore(directory, new TestProtector());
            var initialLoad = store.Load();
            Check(initialLoad.SchemaVersion == 5 && !initialLoad.SmartPunctuationEnabled && !initialLoad.PolishEnabled && !initialLoad.PreferFastDelivery);

            // 2. Existing v2.8.1 / 3.0.0-alpha.2 user (SchemaVersion 4 with all three flags true) -> overridden to false on upgrade.
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                """{"schemaVersion":4,"workspaceId":"ws-prod","hotkey":"F8","highAccuracyEnabled":true,"smartPunctuationEnabled":true,"polishEnabled":true,"preferFastDelivery":true}""");
            var migratedV4 = store.Load();
            Check(migratedV4.SchemaVersion == 5 && !migratedV4.SmartPunctuationEnabled && !migratedV4.PolishEnabled && !migratedV4.PreferFastDelivery,
                "SchemaVersion 4 升级至 5 必须强制覆写关闭三个参数");
            Check(migratedV4.WorkspaceId == "ws-prod" && migratedV4.Hotkey == "F8" && migratedV4.HighAccuracyEnabled,
                "SchemaVersion 5 迁移必须完整保留其他用户设置");

            // 3. Ancient config without schemaVersion property -> also overridden to false.
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                """{"legacyEndpoint":true,"smartPunctuationEnabled":true,"polishEnabled":true,"preferFastDelivery":true}""");
            var migratedLegacy = store.Load();
            Check(migratedLegacy.SchemaVersion == 5 && !migratedLegacy.SmartPunctuationEnabled && !migratedLegacy.PolishEnabled && !migratedLegacy.PreferFastDelivery,
                "无 schemaVersion 的旧配置升级也必须覆写关闭三个参数");

            // 4. Explicit user re-enable on SchemaVersion 5 -> preserved across restarts without re-overwriting.
            store.Save(migratedV4 with { SmartPunctuationEnabled = true, PolishEnabled = true, PreferFastDelivery = true }, new("B_KEY", "D_KEY"));
            var reopened = new SettingsStore(directory, new TestProtector()).Load();
            Check(reopened.SchemaVersion == 5 && reopened.SmartPunctuationEnabled && reopened.PolishEnabled && reopened.PreferFastDelivery,
                "用户在 3.0.0 手动开启并保存后重启不得再次被重置");
            return Task.CompletedTask;
        }));
        await test("更新：3.0.1 退出阶段 WinUI 异常重入保护、COM 0x800710DD 隔离与日志风暴封顶", async () =>
        {
            var events = new List<string>();
            var guard = new ShutdownExceptionGuard();
            int dialogCalls = 0;

            // 1. A closing window throwing COMException (0x800710DD) inside showErrorAsync must never escape or recurse.
            var closingWindowComError = new System.Runtime.InteropServices.COMException("Window is closing", unchecked((int)0x800710DD));
            await guard.HandleUnhandledAsync(
                new InvalidOperationException("Late UI callback"),
                (ev, _) => events.Add(ev),
                () =>
                {
                    dialogCalls++;
                    throw closingWindowComError;
                });
            Check(dialogCalls == 1 && !guard.IsShowingError, "错误对话框抛 COMException(0x800710DD) 时必须被安全吞掉并释放重入锁");
            Check(events.Count == 1 && events[0] == "UnhandledUiException", "首次异常应准确记录 1 条 UnhandledUiException");

            // 2. Re-entrant dispatcher exceptions while a dialog is awaiting must be suppressed without nested dialog calls.
            events.Clear();
            var dialogGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstTask = guard.HandleUnhandledAsync(
                new InvalidOperationException("Primary UI fault"),
                (ev, _) => events.Add(ev),
                async () =>
                {
                    dialogCalls++;
                    await dialogGate.Task;
                });
            Check(guard.IsShowingError, "对话框打开期间 IsShowingError 应为 true");
            for (int i = 0; i < 20; i++)
            {
                await guard.HandleUnhandledAsync(
                    closingWindowComError,
                    (ev, _) => events.Add(ev),
                    () => throw new InvalidOperationException("Must not re-enter dialog"));
            }
            dialogGate.SetResult();
            await firstTask;
            Check(dialogCalls == 2 && !guard.IsShowingError, "重入异常期间不得再次调用 showErrorAsync，结束后应释放状态");
            Check(events.Count(e => e == "UnhandledUiExceptionSuppressed") == ShutdownExceptionGuard.MaxSuppressedReentrantLogs,
                "重入抑制日志必须严格封顶，禁止无限刷屏");

            // 3. Even a 5,000-exception storm outside shutdown must stay strictly log-bounded and never fault.
            var stormEvents = new List<string>();
            var stormGuard = new ShutdownExceptionGuard();
            int stormDialogs = 0;
            for (int i = 0; i < 5000; i++)
            {
                await stormGuard.HandleUnhandledAsync(
                    closingWindowComError,
                    (ev, _) => stormEvents.Add(ev),
                    () => { stormDialogs++; throw closingWindowComError; });
            }
            Check(stormEvents.Count == ShutdownExceptionGuard.MaxUnhandledLogs + 1 &&
                  stormEvents[^1] == "UnhandledUiExceptionLogLimitReached",
                $"高频异常风暴日志数必须封顶为 {ShutdownExceptionGuard.MaxUnhandledLogs + 1} 条（实际 {stormEvents.Count} 条）");

            // 4. Once BeginShutdown() is called, zero dialogs are invoked and shutdown logs are capped at MaxShutdownIgnoredLogs.
            var shutdownEvents = new List<string>();
            stormGuard.BeginShutdown();
            Check(stormGuard.IsShuttingDown, "BeginShutdown 后 IsShuttingDown 必须为 true");
            int postShutdownDialogs = 0;
            await stormGuard.TryShowErrorAsync(() => { postShutdownDialogs++; return Task.CompletedTask; });
            for (int i = 0; i < 1000; i++)
            {
                await stormGuard.HandleUnhandledAsync(
                    closingWindowComError,
                    (ev, _) => shutdownEvents.Add(ev),
                    () => { postShutdownDialogs++; return Task.CompletedTask; });
            }
            Check(postShutdownDialogs == 0, "进入退出阶段后严禁再调用任何对话框或访问窗口 Content");
            Check(shutdownEvents.Count == ShutdownExceptionGuard.MaxShutdownIgnoredLogs &&
                  shutdownEvents.All(e => e == "ShutdownUiExceptionIgnored"),
                "退出阶段被忽略的晚到 UI 异常日志必须严格封顶为 3 条");

            // 5. Verify v3.0.1 and v3.0.2 formal release upgrade detection from 2.8.1, 3.0.0-alpha.2, 3.0.0, and 3.0.1.
            string v301 = Metadata("v3.0.1");
            Check(GitHubUpdates.ParseRelease(v301, new(2, 8, 1, 0), currentIsPrerelease: false)?.Tag == "v3.0.1", "2.8.1 应能升级至 v3.0.1");
            Check(GitHubUpdates.ParseRelease(v301, new(3, 0, 0, 0), currentIsPrerelease: true)?.Tag == "v3.0.1", "3.0.0-alpha.2 应能升级至 v3.0.1");
            Check(GitHubUpdates.ParseRelease(v301, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.1", "3.0.0 正式版应能自动无感升级至 v3.0.1");
            Check(GitHubUpdates.ParseRelease(v301, new(3, 0, 1, 0), currentIsPrerelease: false) == null, "3.0.1 正式版不应重复提示升级 v3.0.1");

            string v302 = Metadata("v3.0.2");
            Check(GitHubUpdates.ParseRelease(v302, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.2", "3.0.0 正式版应能直接升级至 v3.0.2");
            Check(GitHubUpdates.ParseRelease(v302, new(3, 0, 1, 0), currentIsPrerelease: false)?.Tag == "v3.0.2", "3.0.1 正式版应能自动无感升级至 v3.0.2");
            Check(GitHubUpdates.ParseRelease(v302, new(3, 0, 2, 0), currentIsPrerelease: false) == null, "3.0.2 正式版不应重复提示升级 v3.0.2");

            string v303 = Metadata("v3.0.3");
            Check(GitHubUpdates.ParseRelease(v303, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.3", "3.0.0 正式版应能直接升级至 v3.0.3");
            Check(GitHubUpdates.ParseRelease(v303, new(3, 0, 1, 0), currentIsPrerelease: false)?.Tag == "v3.0.3", "3.0.1 正式版应能直接升级至 v3.0.3");
            Check(GitHubUpdates.ParseRelease(v303, new(3, 0, 2, 0), currentIsPrerelease: false)?.Tag == "v3.0.3", "3.0.2 正式版应能自动无感升级至 v3.0.3");
            Check(GitHubUpdates.ParseRelease(v303, new(3, 0, 3, 0), currentIsPrerelease: false) == null, "3.0.3 正式版不应重复提示升级 v3.0.3");

            string v304 = Metadata("v3.0.4");
            Check(GitHubUpdates.ParseRelease(v304, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.4", "3.0.0 正式版应能直接升级至 v3.0.4");
            Check(GitHubUpdates.ParseRelease(v304, new(3, 0, 1, 0), currentIsPrerelease: false)?.Tag == "v3.0.4", "3.0.1 正式版应能直接升级至 v3.0.4");
            Check(GitHubUpdates.ParseRelease(v304, new(3, 0, 2, 0), currentIsPrerelease: false)?.Tag == "v3.0.4", "3.0.2 正式版应能直接升级至 v3.0.4");
            Check(GitHubUpdates.ParseRelease(v304, new(3, 0, 3, 0), currentIsPrerelease: false)?.Tag == "v3.0.4", "3.0.3 正式版应能自动无感升级至 v3.0.4");
            Check(GitHubUpdates.ParseRelease(v304, new(3, 0, 4, 0), currentIsPrerelease: false) == null, "3.0.4 正式版不应重复提示升级 v3.0.4");

            string v305 = Metadata("v3.0.5");
            Check(GitHubUpdates.ParseRelease(v305, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.5", "3.0.0 正式版应能直接升级至 v3.0.5");
            Check(GitHubUpdates.ParseRelease(v305, new(3, 0, 2, 0), currentIsPrerelease: false)?.Tag == "v3.0.5", "3.0.2 正式版应能直接升级至 v3.0.5");
            Check(GitHubUpdates.ParseRelease(v305, new(3, 0, 3, 0), currentIsPrerelease: false)?.Tag == "v3.0.5", "3.0.3 正式版应能直接升级至 v3.0.5");
            Check(GitHubUpdates.ParseRelease(v305, new(3, 0, 4, 0), currentIsPrerelease: false)?.Tag == "v3.0.5", "3.0.4 正式版应能自动无感升级至 v3.0.5");
            Check(GitHubUpdates.ParseRelease(v305, new(3, 0, 5, 0), currentIsPrerelease: false) == null, "3.0.5 正式版不应重复提示升级 v3.0.5");

            string v306 = Metadata("v3.0.6");
            Check(GitHubUpdates.ParseRelease(v306, new(3, 0, 0, 0), currentIsPrerelease: false)?.Tag == "v3.0.6", "3.0.0 正式版应能直接升级至 v3.0.6");
            Check(GitHubUpdates.ParseRelease(v306, new(3, 0, 3, 0), currentIsPrerelease: false)?.Tag == "v3.0.6", "3.0.3 正式版应能直接升级至 v3.0.6");
            Check(GitHubUpdates.ParseRelease(v306, new(3, 0, 4, 0), currentIsPrerelease: false)?.Tag == "v3.0.6", "3.0.4 正式版应能直接升级至 v3.0.6");
            Check(GitHubUpdates.ParseRelease(v306, new(3, 0, 5, 0), currentIsPrerelease: false)?.Tag == "v3.0.6", "3.0.5 正式版应能自动无感升级至 v3.0.6");
            Check(GitHubUpdates.ParseRelease(v306, new(3, 0, 6, 0), currentIsPrerelease: false) == null, "3.0.6 正式版不应重复提示升级 v3.0.6");
        });

        await test("窗口焦点与Z序：3.0.3 设置窗口被遮挡时恢复顶层显示、不残留永久置顶且不打断自身浮层与最大化状态", () =>
        {
            if (OperatingSystem.IsWindows())
            {
            const int SwShowNoActivate = 4;
            const int SwShowMinNoActive = 7;
            const uint ExToolNoActivate = 0x08000080; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            const uint ExTopmostToolNoActivate = 0x08000088; // + WS_EX_TOPMOST
            const int WsPopupOverlapped = unchecked((int)0x80CF0000);
            const int WsPopup = unchecked((int)0x80000000);

            IntPtr target = IntPtr.Zero, cover = IntPtr.Zero, ownedPopup = IntPtr.Zero, topmostCapsule = IntPtr.Zero;
            try
            {
                target = CreateTestWindow(ExToolNoActivate, "STATIC", "VI_TestTarget", WsPopupOverlapped, -18000, -18000, 260, 180, IntPtr.Zero);
                cover = CreateTestWindow(ExToolNoActivate, "STATIC", "VI_TestCover", WsPopup, -18000, -18000, 260, 180, IntPtr.Zero);
                ownedPopup = CreateTestWindow(ExToolNoActivate, "STATIC", "VI_TestOwned", WsPopup, -18000, -18000, 140, 120, target);
                topmostCapsule = CreateTestWindow(ExTopmostToolNoActivate, "STATIC", "VI_TestCapsule", WsPopup, -18000, -18000, 160, 56, IntPtr.Zero);
                Check(target != IntPtr.Zero && cover != IntPtr.Zero && ownedPopup != IntPtr.Zero && topmostCapsule != IntPtr.Zero,
                    "应能创建隔离的屏幕外 Win32 窗口用于 Z 序回归验证");

                _ = ShowTestWindow(target, SwShowNoActivate);
                _ = ShowTestWindow(ownedPopup, SwShowNoActivate);
                _ = ShowTestWindow(topmostCapsule, SwShowNoActivate);
                Check(!RealtimeTranscription.Desktop.WindowForeground.IsCoveredByNonTopmostWindow(target),
                    "胶囊置顶浮窗与自身拥有的弹窗/文件框不应被误判为外部遮挡窗口");

                // Cover target with a normal (non-topmost) overlapping window.
                _ = ShowTestWindow(cover, SwShowNoActivate);
                _ = SetTestWindowPos(cover, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0013);
                Check(RealtimeTranscription.Desktop.WindowForeground.IsCoveredByNonTopmostWindow(target),
                    "普通窗口盖在已打开的设置窗口上方时必须被识别为被遮挡");

                // 1. Direct click Z-order recovery lifts target above cover without leaving WS_EX_TOPMOST set.
                bool raised = RealtimeTranscription.Desktop.WindowForeground.RaiseIfCoveredOnDirectClick(target, out _);
                Check(raised && !RealtimeTranscription.Desktop.WindowForeground.IsCoveredByNonTopmostWindow(target),
                    "点击被遮挡的设置窗口时应立即将其提升至覆盖窗口上方");
                Check((GetTestWindowLongPtr(target, -20).ToInt64() & 0x8L) == 0,
                    "提升 Z 序后不得在主窗口残留永久 WS_EX_TOPMOST 标志");

                // 2. OpenManager / BringToFront recovers an already-visible covered window.
                _ = SetTestWindowPos(cover, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0013);
                Check(RealtimeTranscription.Desktop.WindowForeground.IsCoveredByNonTopmostWindow(target),
                    "再次被其他窗口覆盖时应能检测到遮挡");
                RealtimeTranscription.Desktop.WindowForeground.BringToFront(target, activate: false);
                Check(!RealtimeTranscription.Desktop.WindowForeground.IsCoveredByNonTopmostWindow(target),
                    "BringToFront 应能把已可见但被其他窗口盖住的设置窗口重新提到最上层");
                Check((GetTestWindowLongPtr(target, -20).ToInt64() & 0x8L) == 0,
                    "BringToFront 后不得残留永久 WS_EX_TOPMOST");

                // 3. Minimized window is restored, while non-minimized state is not clobbered.
                _ = ShowTestWindow(target, SwShowMinNoActive);
                Check(IsTestWindowIconic(target), "最小化测试窗口应处于 Iconic 状态");
                bool restoreCallbackCalled = false;
                RealtimeTranscription.Desktop.WindowForeground.BringToFront(
                    target,
                    restoreMinimizedPresenter: () => restoreCallbackCalled = true,
                    activate: false);
                Check(!IsTestWindowIconic(target) && restoreCallbackCalled,
                    "最小化状态下唤醒时应恢复窗口");

                restoreCallbackCalled = false;
                RealtimeTranscription.Desktop.WindowForeground.BringToFront(
                    target,
                    restoreMinimizedPresenter: () => restoreCallbackCalled = true,
                    activate: false);
                Check(!restoreCallbackCalled,
                    "非最小化窗口（如正常或最大化但被其他窗口遮挡）唤醒时严禁误调 Restore 破坏最大化尺寸");
            }
            finally
            {
                if (topmostCapsule != IntPtr.Zero) _ = DestroyTestWindow(topmostCapsule);
                if (ownedPopup != IntPtr.Zero) _ = DestroyTestWindow(ownedPopup);
                if (cover != IntPtr.Zero) _ = DestroyTestWindow(cover);
                if (target != IntPtr.Zero) _ = DestroyTestWindow(target);
            }
            }
            return Task.CompletedTask;
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateTestWindow(uint exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu = default, IntPtr instance = default, IntPtr param = default);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyTestWindow(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowTestWindow(IntPtr window, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetTestWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetTestWindowLongPtr(IntPtr window, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsIconic")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsTestWindowIconic(IntPtr window);
}
