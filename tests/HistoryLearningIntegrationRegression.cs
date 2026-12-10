using System.Text.Json;
using RealtimeTranscription.Core;
using RealtimeTranscription.Infrastructure;

internal static class HistoryLearningIntegrationRegression
{
    const string Heard = "磁钢度", Candidate = "磁刚度";
    const string First = "根据离子束的动量与电荷选择磁钢度，由此计算偏转磁铁需要的磁场。";
    const string Second = "明天在加速器上扫描不同磁钢度的束流，记录分析磁铁的励磁曲线。";

    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    static async Task<HttpResponseMessage> Predict(HttpRequestMessage request, CancellationToken token)
    {
        using var call = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        using var input = JsonDocument.Parse(call.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
        var evidence = input.RootElement.GetProperty("segments").EnumerateArray()
            .Where(s => s.GetProperty("text").GetString()!.Contains(Heard, StringComparison.Ordinal))
            .Select(s => new { source_segment_id = s.GetProperty("source_segment_id").GetString(), evidence_text = s.GetProperty("text").GetString() }).ToArray();
        var response = new
        {
            topics = new[] { new { name = "加速器束流输运", relevance = 5, evidence } },
            terms = new[] { new { text = Candidate, heard_form = Heard, topic = "加速器束流输运", relevance = 5, difficulty = 5,
                risk_type = "homophone", risk_reason = "钢与刚在普通话中同音", relation = "偏转磁铁的磁场与束流动量有关", confusion = "", extended = true, evidence } }
        };
        return ControllerFixture.Reply(JsonSerializer.Serialize(response));
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("两次未修改的听写经历史学习后只有建议写法进入下次识别请求，撤回一处来源即移除", async () =>
        {
            await using var f = await ControllerFixture.Create(Predict);
            var first = await f.Seed(First);
            var second = await f.Seed(Second);
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);
            await f.App.RefreshDomainLexiconAsync(false);
            await f.Reopen();
            using var frame = JsonDocument.Parse(BailianProtocol.Start("next-turn", f.App.Settings, f.App.NextHotwords()));
            var vocabulary = frame.RootElement.GetProperty("payload").GetProperty("parameters").GetProperty("vocabulary");
            Check(vocabulary.EnumerateObject().Count() == 1 && vocabulary.GetProperty(Candidate).GetInt32() == 3,
                "识别请求应为跨轮实证易混词赋予分级权重 3");
            Check(f.App.Terms.Single().Alias.Length == 0 && (await f.App.Repository.ActiveCorrectionTermsAsync("default")).Count == 0,
                "模型猜测不可创建自动替换");
            Check((await f.App.Repository.SegmentsAsync(first.Session.Id)).Single().RawText == First
                && (await f.App.Repository.SegmentsAsync(second.Session.Id)).Single().FinalText == Second, "历史文本被模型改写");
            Check(f.App.DomainReport().Contains(Heard) && f.App.DomainReport().Contains(Candidate), "报告没有区分听写原文和推测写法");
            string exported = TermExchange.Export(f.App.Terms);
            var imported = TermExchange.Parse(exported, ".json", "other").Single();
            Check(exported.Contains(Candidate) && !exported.Contains(Heard) && !exported.Contains(First)
                && imported.Text == Candidate && imported.PredictionTopic == "" && imported.Evidence.Count == 0,
                "词库交换文件中夹带了历史或模型推测依据");
            await f.App.LoadSessionAsync(first.Session);
            await f.App.SetSessionLearningAsync(false);
            Check(f.App.NextHotwords().Count == 0 && f.App.Terms.Count == 0, "证据撤回后推测仍残留或可继续注入");
        });

        await test("推测词尊重已有个人写法，禁用决定跨来源删除和重新分析仍生效", async () =>
        {
            await using var f = await ControllerFixture.Create(Predict);
            var first = await f.Seed(First);
            await f.Seed(Second);
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);
            await f.App.RefreshDomainLexiconAsync();
            var prediction = f.App.Terms.Single();
            await f.App.SaveTermAsync(new() { Text = Heard });
            Check(f.App.NextHotwords().Single().Text == Heard, "已启用的个人原写法被猜测热词竞争");
            await f.App.SaveTermAsync(prediction with { State = TermState.Disabled });
            await f.App.DeleteSessionAsync(first.Session);
            var disabled = f.App.Terms.Single(t => t.Text == Candidate);
            Check(disabled.State == TermState.Disabled && disabled.PredictionHeardForm.Length == 0, "删除来源破坏禁用决定或残留原文假设");
            await f.Seed(First);
            await f.App.RefreshDomainLexiconAsync();
            Check(f.App.NextHotwords().Single().Text == Heard, "后续分析复活被禁用的候选");
        });

        await test("确认后再次调整权重仍可撤回来源，改名与跨项目移动清除推测说明", async () =>
        {
            foreach (var change in new[] { "weight", "rename", "scope" })
            {
                await using var f = await ControllerFixture.Create(Predict);
                var first = await f.Seed(First);
                await f.Seed(Second);
                await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);
                await f.App.RefreshDomainLexiconAsync();
                await f.App.SaveTermAsync(f.App.Terms.Single() with { Weight = 2 });
                var confirmed = f.App.Terms.Single();
                await f.App.SaveTermAsync(change switch
                {
                    "weight" => confirmed with { Weight = 4 },
                    "rename" => confirmed with { Text = "偏转磁铁" },
                    _ => confirmed with { Scope = "*" }
                });
                var updated = f.App.Terms.Single();
                if (change == "weight")
                    Check(updated.Evidence.Count == 2 && updated.PredictionHeardForm == Heard, "再次编辑丢失疑似误识的证据");
                else
                    Check(updated.Evidence.Count == 0 && updated.PredictionHeardForm == "" && updated.PredictionTopic == "",
                        "改名或移动范围后仍携带原项目预测依据");
                await f.App.DeleteSessionAsync(first.Session);
                // Re-save the pre-deletion copy just as an already-open dialog would.
                await f.App.SaveTermAsync(updated with { Pinned = true });
                var last = f.App.Terms.Single();
                Check(last.PredictionHeardForm == "" && last.PredictionTopic == "" && last.Evidence.All(e => e.SessionId != first.Session.Id)
                    && last.Text == updated.Text && last.Scope == updated.Scope && last.Pinned, "个人词条复活被清除的推测或丢失编辑");
            }
        });

        await test("历史样本与当前会话的修订号不同，在发出 DeepSeek 请求前停止", async () =>
        {
            await using var f = await ControllerFixture.Create(Predict);
            var first = await f.Seed(First);
            await f.Seed(Second);
            var revised = first.Segment with { RawText = "本轮已重新识别，等待保存。", SourceRevision = 2, Revision = 2 };
            await f.App.Repository.SaveSegmentAsync(first.Session, revised);
            await f.App.LoadSessionAsync(first.Session);
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);
            // Recreate the old read snapshot deterministically while leaving the
            // live actor and its pending-write state unchanged.
            await f.App.Repository.SaveSegmentAsync(first.Session, first.Segment with { Revision = 3 });
            await f.App.RefreshDomainLexiconAsync(false);
            Check(f.Calls == 0 && f.App.Terms.Count == 0, "过时的原文越过了发送前的版本检查");
        });

        await test("历史整理占用词库任务时合并后台学习请求，空闲后无需再听写即可学习", async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var f = await ControllerFixture.Create(async (request, token) =>
            {
                using var call = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                if (call.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == DomainLexicon.Prompt)
                    return await Predict(request, token);
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return ControllerFixture.Reply("{\"terms\":[]}");
            });
            var first = await f.Seed(First);
            await f.Seed(Second);
            await f.App.LoadSessionAsync(first.Session);
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);
            var foreground = f.App.ExtractAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await f.App.RefreshDomainLexiconAsync(false);
                await f.App.RefreshDomainLexiconAsync(false);
                Check(f.Calls == 1, "后台抢占了手动整理");
            }
            finally { release.TrySetResult(); await foreground; }
            await f.App.RetryDeferredDomainRefreshAsync();
            await f.App.RetryDeferredDomainRefreshAsync();
            Check(f.Calls == 2 && f.App.NextHotwords().Single().Text == Candidate, "最后一批听写遗漏或被重复分析");
        });

        await test("采样预算覆盖独立长听写，后台学习及整理不占用前台操作标志", async () =>
        {
            await using var f = await ControllerFixture.Create((request, token) => Task.FromResult(
                ControllerFixture.Reply("{\"topics\":[],\"terms\":[]}")));
            var source = await f.Seed(First);
            for (int i = 0; i < 11; i++) await f.Seed(new string('长', 1100));
            var samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None);
            Check(samples.Any(s => s.Session.Id == source.Session.Id && s.Recent) && samples.Sum(s => JsonCodec.Count(s.Text)) <= 3000,
                "少数长听写耗尽近期样本预算");
            await f.App.LoadSessionAsync(source.Session);
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true, AutoExtract = true }, f.App.Keys);
            var busy = new List<bool>();
            f.App.Extracting += busy.Add;
            await f.App.RefreshDomainLexiconAsync(false);
            await f.App.ExtractAsync(true);
            Check(f.Calls == 2 && busy.Count == 0, "自动任务阻止启动新一轮录音");
            await f.App.RefreshDomainLexiconAsync();
            Check(busy.SequenceEqual([true, false]), "手动整理未报告前台状态");
        });
    }
}
