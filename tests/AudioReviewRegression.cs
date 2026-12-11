using RealtimeTranscription.Core;
using RealtimeTranscription.Desktop;
using System.Runtime.InteropServices;

internal static class AudioReviewRegression
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Check(bool value, string message) { if (!value) throw new Exception(message); }
        static Task Sync(Action action) { action(); return Task.CompletedTask; }
        static void Incomplete(Action action)
        {
            try { action(); } catch (AudioCaptureIntegrityException) { return; }
            throw new Exception("Incomplete native audio was accepted as continuous");
        }
        await test("静音设备包经PCM解码与16kHz转换后仍为零电平", () => Sync(() =>
        {
            foreach (var format in new[]
            {
                new PcmInputFormat(48000,2,8,2,PcmEncoding.Integer),
                new PcmInputFormat(48000,2,16,4,PcmEncoding.Integer),
                new PcmInputFormat(48000,2,24,6,PcmEncoding.Integer),
                new PcmInputFormat(48000,2,32,8,PcmEncoding.Integer),
                new PcmInputFormat(48000,2,32,8,PcmEncoding.Float),
                new PcmInputFormat(48000,2,64,16,PcmEncoding.Float)
            })
            {
                var decoder = new PcmDecoder(format);
                int bytes = 480 * format.BlockAlign;
                var storage = Enumerable.Repeat((byte)0x5a, bytes + 2).ToArray();
                decoder.FillSilence(storage.AsSpan(1, bytes));
                var decoded = decoder.Decode(storage.AsSpan(1, bytes), out float rms);
                Check(decoded.Length == 480 && decoded.All(sample => sample == 0) && rms == 0,
                    $"{format}: silent capture became a voice signal");
                var pcm16 = new PcmResampler(format.SampleRate).Add(decoded, true);
                Check(pcm16.Length == 160 && pcm16.All(sample => sample == 0),
                    $"{format}: silent capture sent nonzero PCM to ASR");
                Check(storage[0] == 0x5a && storage[^1] == 0x5a, "Wrote beyond the native packet's rented buffer slice");
            }
        }));
        static COMException MissingEndpoint() => new("Endpoint not found", unchecked((int)0x80070490));
        await test("录音设备通知按本轮实际麦克风和默认角色决定是否停止", () => Sync(() =>
        {
            const AudioEndpointSource console = AudioEndpointSource.Console, comm = AudioEndpointSource.Communications;
            bool Affected(string? id, AudioEndpointSource? role, AudioEndpointSource source = console)
                => AudioEndpointSelection.AffectsRecording("usb", source, id, role);
            Check(Affected("USB", null) && !Affected("other", null), "Device removal ignored the active endpoint");
            Check(!Affected("other", comm, AudioEndpointSource.Selected), "Explicit microphone followed a default change");
            Check(Affected("other", console) && Affected(null, console), "A change to the fallback recording role was missed");
            Check(Affected("headset", comm) && !Affected("USB", comm) && !Affected(null, comm),
                "A higher-priority default must point to a different device to interrupt capture");
            Check(!Affected("other", AudioEndpointSource.Multimedia), "An unrelated lower-priority default interrupted capture");
            Check(Affected("other", AudioEndpointSource.Multimedia, AudioEndpointSource.OnlyActive),
                "A new default device was ignored during single-device fallback");
            Check(AudioEndpointSelection.AffectsRecording(null, comm, null, comm)
                && !AudioEndpointSelection.AffectsRecording(null, comm, "new", console),
                "Pending default selection should only respond to communications role changes");
        }));
        static Exception Failure(Action attempt)
        {
            try { attempt(); }
            catch (Exception error) { return error; }
            throw new Exception("Expected endpoint selection to fail");
        }

        await test("已选麦克风断开后临时使用通信设备，重连后下一轮恢复已选设备", () => Sync(() =>
        {
            foreach (Exception unavailable in new Exception[]
            {
                MissingEndpoint(), new AudioEndpointUnavailableException(),
                new COMException("Endpoint invalidated", unchecked((int)0x88890004))
            })
            {
                bool reconnected = false;
                var opened = new List<string>();
                string Open(string id)
                {
                    opened.Add(id);
                    if (id == "saved" && !reconnected) throw unavailable;
                    return id;
                }
                string DefaultId(AudioEndpointSource role) => role == AudioEndpointSource.Communications
                    ? "headset" : throw new Exception("Unexpected default role");
                IReadOnlyList<string> ActiveIds() => throw new Exception("Unexpected inventory lookup");

                string result = AudioEndpointSelection.Open("saved", Open, DefaultId, ActiveIds, out var source);
                Check(result == "headset" && source == AudioEndpointSource.Communications
                    && opened.SequenceEqual(["saved", "headset"]), "Unavailable selection did not use the communications device");
                reconnected = true;
                result = AudioEndpointSelection.Open("saved", Open, _ => throw new Exception("Unexpected default lookup"), ActiveIds, out source);
                Check(result == "saved" && source == AudioEndpointSource.Selected && opened.SequenceEqual(["saved", "headset", "saved"]),
                    "Reconnected selected device was not restored");
            }
        }));
        await test("按通信、常规、多媒体顺序查找 Windows 默认录音设备", () => Sync(() =>
        {
            AudioEndpointSource[] roles = [AudioEndpointSource.Communications, AudioEndpointSource.Console, AudioEndpointSource.Multimedia];
            for (int index = 0; index < roles.Length; index++)
            {
                var queried = new List<AudioEndpointSource>();
                string DefaultId(AudioEndpointSource role)
                {
                    queried.Add(role);
                    return role == roles[index] ? "available" : throw MissingEndpoint();
                }
                string result = AudioEndpointSelection.Open("", id => id, DefaultId,
                    () => throw new Exception("Unexpected inventory lookup"), out var source);
                Check(result == "available" && source == roles[index] && queried.SequenceEqual(roles.Take(index + 1)),
                    "Wrong default input role, or search continued past the first available role");
            }
        }));
        await test("已选设备和多个默认角色指向同一失效端点时只尝试打开一次", () => Sync(() =>
        {
            var opened = new List<string>();
            string Open(string id)
            {
                opened.Add(id);
                return id == "stale" ? throw MissingEndpoint() : id;
            }
            string result = AudioEndpointSelection.Open("stale", Open, role => role == AudioEndpointSource.Multimedia ? "active" : "stale",
                () => throw new Exception("Unexpected inventory lookup"), out var source);
            Check(result == "active" && source == AudioEndpointSource.Multimedia && opened.SequenceEqual(["stale", "active"]),
                "Stale endpoint was reopened or the usable multimedia microphone was skipped");

            opened.Clear();
            var error = Failure(() => AudioEndpointSelection.Open("", Open, _ => "stale", () => ["stale"], out _));
            Check(error.HResult == MissingEndpoint().HResult && opened.SequenceEqual(["stale"]),
                "A stale device was reopened after inventory listed it again");
        }));
        await test("无默认设备时可使用唯一活动麦克风，多台时要求明确选择，无设备保留 HRESULT", () => Sync(() =>
        {
            var missing = MissingEndpoint();
            string DefaultId(AudioEndpointSource role) => throw missing;
            string only = AudioEndpointSelection.Open("", id => id, DefaultId, () => ["only"], out var source);
            Check(only == "only" && source == AudioEndpointSource.OnlyActive, "Sole active microphone was not used");

            string UnexpectedOpen(string id) => throw new Exception("Unexpected microphone activation");
            var ambiguous = Failure(() => AudioEndpointSelection.Open("", UnexpectedOpen, DefaultId, () => ["left", "right"], out _));
            Check(ambiguous is AudioEndpointChoiceRequiredException, "Selected an arbitrary microphone when multiple devices were active");
            var none = Failure(() => AudioEndpointSelection.Open("", UnexpectedOpen, DefaultId, () => [], out _));
            Check(ReferenceEquals(none, missing), "Missing device HRESULT or exception was replaced");
        }));
        await test("权限、占用、格式、音频服务和未知故障保留原异常并停止选择", () => Sync(() =>
        {
            foreach (Exception failure in new Exception[]
            {
                new COMException("Access denied", unchecked((int)0x80070005)),
                new COMException("Device busy", unchecked((int)0x8889000a)),
                new COMException("Unsupported format", unchecked((int)0x88890008)),
                new COMException("Audio service stopped", unchecked((int)0x88890010)),
                new COMException("Invalid argument", unchecked((int)0x80070057)),
                new ExternalException("Unrelated subsystem", unchecked((int)0x80070490)),
                new IOException("Unrelated I/O failure")
            })
            {
                string Open(string id) => throw failure;
                IReadOnlyList<string> ActiveIds() => throw new Exception("Unexpected inventory lookup");
                string DefaultId(AudioEndpointSource role) => role == AudioEndpointSource.Communications
                    ? "headset" : throw new Exception("Unexpected default role");
                var selected = Failure(() => AudioEndpointSelection.Open("saved", Open,
                    _ => throw new Exception("Unexpected default lookup"), ActiveIds, out _));
                var duringOpen = Failure(() => AudioEndpointSelection.Open("", Open, DefaultId, ActiveIds, out _));
                var duringLookup = Failure(() => AudioEndpointSelection.Open("", id => id,
                    role => role == AudioEndpointSource.Communications ? throw failure : "other", ActiveIds, out _));
                Check(ReferenceEquals(selected, failure) && ReferenceEquals(duringOpen, failure) && ReferenceEquals(duringLookup, failure),
                    "An unrelated error was swallowed or a different microphone was tried");
            }
        }));
        await test("原生采样首包标记兼容，后续位置连续才能接受", () => Sync(() =>
        {
            var timeline = new AudioPacketTimeline(48000);
            Check(timeline.Inspect(480, 0, 1_000_000, true, false).FramesToKeep == 480, "First startup flag");
            Check(timeline.Inspect(480, 480, 1_100_000, false, false).FramesToKeep == 480, "Continuous packet");
            Check(timeline.Covers(1_200_000) && !timeline.Covers(1_200_001), "Observed native endpoint");
        }));
        await test("原生位置跳跃或中断保留PCM并降级收尾，仅正向缺口提示核对", () => Sync(() =>
        {
            foreach (var next in new[] { (Position: 960L, Flag: false), (Position: 240L, Flag: false), (Position: 480L, Flag: true) })
            {
                var timeline = new AudioPacketTimeline(48000);
                timeline.Inspect(480, 0, 1_000_000, false, false);
                var packet=timeline.Inspect(480,next.Position,1_100_000,next.Flag,false,1_150_000);
                Check(packet.FramesToKeep==480&&!packet.ReachedStop&&timeline.RequiresDeviceStop,"Metadata must not discard PCM");
                Check(timeline.ReportedGapFrames==(next.Position==960?480:0),"Positive gap accounting");
            }
        }));
        await test("无效、相同或倒退的原生时钟保留PCM，不能用于裁剪边界", () => Sync(() =>
        {
            foreach(long timestamp in new[]{-1L,900_000L,1_000_000L,1_100_000L})
            {
                var timeline=new AudioPacketTimeline(48000);
                timeline.Inspect(480,0,1_000_000,false,false);
                var packet=timeline.Inspect(480,480,timestamp,false,timestamp==1_100_000,1_050_000);
                Check(packet.FramesToKeep==480&&!packet.ReachedStop&&timeline.RequiresDeviceStop&&!timeline.Covers(1_050_000),"Bad clock used for clipping");
            }
        }));
        await test("重复批次位置累积样本，恢复位置后不虚报缺口", () => Sync(() =>
        {
            var timeline=new AudioPacketTimeline(48000);
            timeline.Inspect(480,0,1_000_000,false,false);
            var repeated=timeline.Inspect(480,0,1_100_000,false,false);
            timeline.Inspect(480,960,1_200_000,false,false);
            Check(repeated.Anomaly.HasFlag(AudioPacketAnomaly.RepeatedPosition)&&timeline.ReportedGapFrames==0,"Repeated batch position treated as lost PCM");
            Check(timeline.RequiresDeviceStop,"Fallback must remain stable for the turn");
        }));
        await test("异常首包时钟和位置溢出不裁掉有效音频，空包长度仍拒绝", () => Sync(() =>
        {
            foreach(var input in new[]{(Position:0L,Time:9_000_000L),(Position:0L,Time:1L),(Position:long.MaxValue,Time:8_000_000L),(Position:-1L,Time:8_000_000L)})
            {
                var timeline=new AudioPacketTimeline(48000);
                var packet=timeline.Inspect(480,input.Position,input.Time,false,false,8_050_000,observedAt:20_000_000);
                Check(packet.FramesToKeep==480&&!packet.ReachedStop&&timeline.RequiresDeviceStop,"Untrusted first timestamp clipped audio");
            }
            var future=new AudioPacketTimeline(48000);
            Check(future.Inspect(480,0,30_000_000,false,false,20_000_000,20_000_000).FramesToKeep==480&&future.RequiresDeviceStop,"Future clock claims stop coverage");
            Incomplete(()=>new AudioPacketTimeline(48000).Inspect(0,0,0,false,false));
        }));
        await test("尾包超时可切换停止设备后排空，不抛采样完整性异常", () => Sync(() =>
        {
            var timeline=new AudioPacketTimeline(48000);
            timeline.Inspect(480,0,1_000_000,false,false);
            timeline.UseDeviceStop();
            var packet=timeline.Inspect(480,480,1_100_000,false,false,1_150_000);
            Check(packet.FramesToKeep==480&&!packet.ReachedStop&&!timeline.Covers(1_150_000),"Fallback tail must be retained");
        }));
        await test("松键后读取覆盖边界的设备尾包，排除松键后样本", () => Sync(() =>
        {
            var timeline = new AudioPacketTimeline(48000);
            var first = timeline.Inspect(480, 0, 1_000_000, false, false, 1_150_000);
            Check(first.FramesToKeep == 480 && !first.ReachedStop && !timeline.Covers(1_150_000), "Must wait for tail packet");
            var tail = timeline.Inspect(480, 480, 1_100_000, false, false, 1_150_000);
            Check(tail.FramesToKeep == 240 && tail.ReachedStop, "Keep exact 5 ms of tail");
            Check(first.FramesToKeep + tail.FramesToKeep == 720, "All 15 ms before release preserved");
        }));
        await test("停止边界精确到样本，边界外包不上传", () => Sync(() =>
        {
            var atStart = new AudioPacketTimeline(48000).Inspect(480, 0, 1_000_000, false, false, 1_000_000);
            Check(atStart.FramesToKeep == 0 && atStart.ReachedStop, "Nothing after release");
            var fractional = new AudioPacketTimeline(48000).Inspect(480, 0, 1_000_000, false, false, 1_000_001);
            Check(fractional.FramesToKeep == 1 && fractional.ReachedStop, "Sample beginning before boundary");
            var atEnd = new AudioPacketTimeline(48000).Inspect(480, 0, 1_000_000, false, false, 1_100_000);
            Check(atEnd.FramesToKeep == 480 && atEnd.ReachedStop, "Full last packet");
        }));
        await test("收尾期间设备包跳跃仍报告缺口", () => Sync(() =>
        {
            var timeline = new AudioPacketTimeline(48000);
            timeline.Inspect(480, 0, 1_000_000, false, false);
            var packet=timeline.Inspect(480,960,1_200_000,false,false,1_150_000);
            Check(packet.FramesToKeep==480&&timeline.ReportedGapFrames==480&&timeline.MidStreamGapFrames==480&&timeline.HasQualityGap&&timeline.RequiresDeviceStop,"Tail gap should preserve text and request review");
        }));
        await test("麦克风阵列冷启动前350ms缓冲区对齐跳跃不误拦首次自动上屏，中段或超长缺口仍告警", () => Sync(() =>
        {
            // 1. Exact 48 kHz 4-ch microphone array cold-start sequence captured from production log:
            // Packet 1 (pos 480, disc), Packet 2 (pos 4320, +3360, disc), Packet 3 (pos 4800, 96 frames, disc),
            // Packet 4 (pos 5280, +384, period realignment), followed by clean continuous speech packets.
            var coldStart = new AudioPacketTimeline(48000);
            coldStart.Inspect(480, 480, 166_995_319_652, discontinuity: true, timestampError: false);
            coldStart.Inspect(480, 4320, 166_996_123_012, discontinuity: true, timestampError: false);
            coldStart.Inspect(96, 4800, 166_996_219_634, discontinuity: true, timestampError: false);
            coldStart.Inspect(480, 5280, 166_996_319_768, discontinuity: false, timestampError: false);
            Check(coldStart.ReportedGapFrames == 3744 && coldStart.StartupGapFrames == 3744 && coldStart.MidStreamGapFrames == 0,
                "Cold-start alignment jumps must remain in raw telemetry without counting as mid-stream gaps");
            Check(coldStart.HasQualityGap, "Before 100 ms of clean post-startup audio arrives, quality gap remains guarded");

            long pos = 5760, ts = 166_996_419_768;
            for (int i = 0; i < 60; i++, pos += 480, ts += 100_000)
                coldStart.Inspect(480, pos, ts, discontinuity: false, timestampError: false);

            Check(coldStart.RequiresDeviceStop && coldStart.ReportedGapFrames == 3744 && !coldStart.HasQualityGap,
                "Cold-start alignment followed by clean speech must keep StopThenDrain but must NOT force clipboard fallback");

            // 2. A real mid-recording dropout after startup has settled MUST still trigger HasQualityGap.
            pos += 960; // 20 ms dropped mid-sentence
            ts += 300_000;
            coldStart.Inspect(480, pos, ts, discontinuity: true, timestampError: false);
            Check(coldStart.MidStreamGapFrames == 960 && coldStart.HasQualityGap,
                "Mid-utterance audio gap after cold start must still trigger clipboard review protection");

            // 3. An oversized (>350 ms) freeze right after packet 1 is a real stall, not buffer alignment.
            var startupFreeze = new AudioPacketTimeline(48000);
            startupFreeze.Inspect(480, 0, 10_000_000, discontinuity: true, timestampError: false);
            startupFreeze.Inspect(480, 20_000, 14_200_000, discontinuity: true, timestampError: false); // ~406 ms jump
            for (int i = 0; i < 30; i++)
                startupFreeze.Inspect(480, 20_480 + i * 480, 14_300_000 + i * 100_000, false, false);
            Check(startupFreeze.MidStreamGapFrames > 0 && startupFreeze.HasQualityGap,
                "A >350 ms stall at stream start must not be masked as benign cold-start alignment");
        }));
        await test("44.1至384kHz降采样保持语音频段并抑制混叠", () => Sync(() =>
        {
            foreach (int rate in new[] { 44100, 48000, 96000, 192000, 384000 })
            {
                static double Rms(short[] signal) => Math.Sqrt(signal.Skip(64).Take(signal.Length - 128).Average(s => Math.Pow(s / 32767.0, 2)));
                double Tone(int hz)
                {
                    var input = Enumerable.Range(0, rate / 10).Select(i => (float)(.5 * Math.Sin(2 * Math.PI * hz * i / rate))).ToArray();
                    return Rms(new PcmResampler(rate).Add(input, true));
                }
                double pass = Tone(1000), rejected = Tone(10000);
                Check(Math.Abs(pass - .5 / Math.Sqrt(2)) < .005, $"{rate}: speech passband altered");
                Check(rejected / pass < .005, $"{rate}: 10 kHz noise aliases into speech ({20 * Math.Log10(rejected / pass):F1} dB)");
            }
        }));
        await test("高采样率随机分块与短尾的输出连续且数量准确", () => Sync(() =>
        {
            foreach (int rate in new[] { 192000, 384000 })
            {
                var input = Enumerable.Range(0, rate / 20 + 17).Select(i => (float)(.3 * Math.Sin(2 * Math.PI * 6000 * i / rate))).ToArray();
                var reference = new PcmResampler(rate).Add(input, true);
                var stream = new PcmResampler(rate); var chunks = new List<short>(); var random = new Random(92);
                for (int offset = 0; offset < input.Length;)
                {
                    int size = Math.Min(random.Next(1, 901), input.Length - offset);
                    chunks.AddRange(stream.Add(input.AsSpan(offset, size))); offset += size;
                }
                chunks.AddRange(stream.Add([], true));
                Check(reference.Length == input.Length * 16000L / rate, "Exact duration");
                Check(reference.SequenceEqual(chunks), "Callback boundaries changed output");
            }
        }));
    }
}
