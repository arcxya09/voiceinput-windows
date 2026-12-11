using RealtimeTranscription.Core;

internal static class CapsuleRegression
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Check(bool ok) { if (!ok) throw new Exception("Capsule feedback regression failed."); }
        await test("胶囊结束标签使用真实投递状态，未知和部分输入不得显示成功", () =>
        {
            var model = new VoicePreviewState();
            model.Begin("first");
            var frame = model.Complete(new("first", "已完成", "已识别的文字") { DeliveryState = "Unknown" })!;
            Check(frame.Text == "已识别的文字" && frame.DeliveryState == "Unknown");
            Check(CapsulePresentation.CompletionLabel(frame.DeliveryState) == "请核对");
            Check(CapsulePresentation.CompletionLabel("Partial") == "部分输入");
            Check(CapsulePresentation.CompletionLabel("Sent") == "已输入");
            Check(CapsulePresentation.CompletionLabel("PasteSent") == "已发起粘贴");
            Check(CapsulePresentation.CompletionLabel("Copied") == "已复制");
            Check(CapsulePresentation.CompletionLabel("CopyFailed") == "复制失败");
            Check(CapsulePresentation.CompletionLabel("Dictated") == "待复制");
            Check(CapsulePresentation.CompletionLabel("Blocked") == "待复制");
            Check(CapsulePresentation.CompletionLabel(null) == "结束");
            return Task.CompletedTask;
        });
        await test("胶囊终态标记与文字同轮传递，旧轮次不能覆盖新一轮", () =>
        {
            var model = new VoicePreviewState();
            model.Begin("first");
            Check(model.Complete(new("first", "已输入", "上一轮") { DeliveryState = "Sent" })?.DeliveryState == "Sent");
            model.Begin("second");
            Check(model.Complete(new("first", "已输入", "迟到内容") { DeliveryState = "Sent" }) == null);
            var frame = model.Complete(new("second", "已取消", "") { DeliveryState = "Cancelled" })!;
            Check(frame.Text.Length == 0 && CapsulePresentation.CompletionLabel(frame.DeliveryState) == "已取消");
            Check(CapsulePresentation.EmptyPreview(frame.Status, true, frame.DeliveryState) == "已取消");
            return Task.CompletedTask;
        });
        await test("单行胶囊无识别文字时显示真实阶段，错误原因仍可见", () =>
        {
            Check(CapsulePresentation.EmptyPreview("正在听", false, null) == "正在聆听");
            Check(CapsulePresentation.EmptyPreview("尾句处理中", false, null) == "正在整理…");
            Check(CapsulePresentation.EmptyPreview("连接失败，请检查网络", true, "Blocked") == "连接失败，请检查网络");
            Check(CapsulePresentation.EmptyPreview("没有需要输入的文字", true, "Empty") == "本轮尚未识别到文字");
            return Task.CompletedTask;
        });
        await test("方案A极简终态展示：直接上屏不追加冗余状态字，复制/取消/空语音/异常展示精简反馈", () =>
        {
            Check(CapsulePresentation.IsDirectDelivery("Sent") && CapsulePresentation.IsDirectDelivery("PasteSent"));
            Check(!CapsulePresentation.IsDirectDelivery("Copied") && !CapsulePresentation.IsDirectDelivery("Cancelled") && !CapsulePresentation.IsDirectDelivery(null));
            Check(CapsulePresentation.TerminalText("已输入", "今天下午开会", "Sent") == "今天下午开会");
            Check(CapsulePresentation.TerminalText("已发起粘贴", "今天下午开会", "PasteSent") == "今天下午开会");
            Check(CapsulePresentation.TerminalText("已输入", "", "Sent") == "");
            Check(CapsulePresentation.TerminalText("已复制", "今天下午开会", "Copied") == "已复制到剪贴板");
            Check(CapsulePresentation.TerminalText("本轮输入已取消。", "半句草稿", "Cancelled") == "已取消");
            Check(CapsulePresentation.TerminalText("没有需要输入的文字。", "", "Empty") == "未识别到文字");
            Check(CapsulePresentation.TerminalText("连接失败，请检查网络", "", "Blocked") == "连接失败，请检查网络");
            Check(CapsulePresentation.TerminalText("失去焦点", "保留正文", "Blocked") == "待复制 · 保留正文");
            Check(CapsulePresentation.TerminalText("部分输入", "保留正文", "Partial") == "部分输入 · 保留正文");
            Check(CapsulePresentation.TerminalText("结果未知", "保留正文", "Unknown") == "请核对 · 保留正文");
            Check(CapsulePresentation.TerminalText("麦克风不可用", "", "StartFailed") == "麦克风不可用");
            return Task.CompletedTask;
        });
        await test("热路径缓存与零拷贝分帧：片段索引、声学滑窗覆盖与PCM分帧保持严格一致", () =>
        {
            // 1. PcmFramer random chunk boundaries match little-endian PCM16 stream byte-for-byte.
            var samples = Enumerable.Range(0, 5173).Select(i => (short)((i * 7919) % 65536 - 32768)).ToArray();
            var framer = new PcmFramer();
            var emitted = new List<byte>();
            var rng = new Random(2026);
            for (int pos = 0; pos < samples.Length;)
            {
                int step = Math.Min(samples.Length - pos, rng.Next(1, 2100));
                foreach (var frame in framer.Add(samples.AsSpan(pos, step)))
                {
                    Check(frame.Length == 3200);
                    emitted.AddRange(frame);
                }
                pos += step;
            }
            foreach (var tail in framer.Add([], finish: true))
            {
                Check(tail.Length > 0 && tail.Length <= 3200 && tail.Length % 2 == 0);
                emitted.AddRange(tail);
            }
            Check(emitted.Count == samples.Length * 2);
            for (int i = 0; i < samples.Length; i++)
            {
                short actual = (short)(emitted[i * 2] | (emitted[i * 2 + 1] << 8));
                Check(actual == samples[i]);
            }

            // 2. AudioEnvironmentAnalyzer ring-buffer overwrite (> 400 frames) preserves exact clipping count.
            var analyzer = new AudioEnvironmentAnalyzer();
            byte[] clippedFrame = new byte[640];
            for (int i = 0; i < clippedFrame.Length; i += 2)
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(clippedFrame.AsSpan(i, 2), short.MaxValue);
            byte[] quietFrame = new byte[640];
            for (int f = 0; f < 50; f++) analyzer.Add(clippedFrame);
            Check(analyzer.Snapshot.ClippedFraction > 0.99);
            for (int f = 0; f < 400; f++) analyzer.Add(quietFrame);
            var afterOverwrite = analyzer.Snapshot;
            Check(afterOverwrite.Frames == 400 && afterOverwrite.ClippedFraction == 0);

            // 3. TranscriptEngine O(1) FindSegment, Segments cache invalidation, and TranscriptText.Render ordering.
            var engine = new TranscriptEngine(new SessionData { Id = "perf-session" }, wholeTurn: true);
            engine.StartTask("t1", []);
            engine.Receive(new("result-generated", "t1", 2, "world", false), false, false, [], false);
            Check(engine.FindSegment("t1", 2)?.PartialText == "world" && engine.SegmentCount == 1);
            var firstSnap = engine.Segments;
            Check(ReferenceEquals(firstSnap, engine.Segments));
            engine.Receive(new("result-generated", "t1", 1, "Hello", true), false, false, [], false);
            engine.Receive(new("result-generated", "t1", 2, "world", true), false, false, [], false);
            engine.SealTask("t1");
            var ordered = engine.Segments;
            Check(!ReferenceEquals(firstSnap, ordered) && ordered.Count == 2);
            string renderedFast = TranscriptText.Render(ordered);
            string renderedUnsorted = TranscriptText.Render(new[] { ordered[1], ordered[0] });
            Check(renderedFast == "Hello world" && renderedUnsorted == "Hello world");
            return Task.CompletedTask;
        });
    }
}
