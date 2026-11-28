using System.Text.Json;
using RealtimeTranscription.Core;
using RealtimeTranscription.Infrastructure;

static class DomainLexiconRegression
{
    static void Check(bool ok, string message = "领域词库断言失败") { if (!ok) throw new Exception(message); }
    const string Text = "本次地下实验讨论束流强度和磁刚度测量，准备检查离子源与束流传输系统，并继续研究相关实验装置的稳定运行。";
    static string Result(string id, string quote = Text, params string[] words)
    {
        var names = words.Length == 0 ? new[] { "束流强度", "磁刚度", "发射度" } : words;
        var evidence = new[] { new { source_segment_id = id, evidence_text = quote } };
        return JsonSerializer.Serialize(new { topics = new[] { new { name = "离子束输运", relevance = 5, evidence } },
            terms = names.Select(text => new { text, extended = !quote.Contains(text), topic = "离子束输运", relevance = 5, difficulty = 4,
                risk_type = "homophone", risk_reason = "近音常用词竞争，具有识别风险", relation = "与当前束流传输话题紧密相关", confusion = "", evidence }) });
    }
    static async Task<string> Respond(HttpRequestMessage request, CancellationToken token)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        Check(body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == DomainLexicon.Prompt);
        using var data = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
        var first = data.RootElement.GetProperty("segments")[0]; return Result(first.GetProperty("source_segment_id").GetString()!, first.GetProperty("text").GetString()!);
    }
    static Task Enable(ControllerFixture f) => f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true }, f.App.Keys);

    private static DomainSample Sample(string turn, string text, bool recent = true)
    {
        var session = new SessionData { Id = turn };
        var segment = new SegmentData { SessionId = turn, RawText = text, AsrState = AsrState.Confirmed, OutputState = OutputState.Published };
        return new(session, segment, text, recent);
    }

    private static DomainPrediction Infer(DomainSample[] samples, params (string Heard, string Text)[] pairs)
    {
        var evidence = samples.Select(s => new { source_segment_id = s.Segment.Id, evidence_text = s.Text }).ToArray();
        var terms = pairs.Select(pair => new
        {
            text = pair.Text, heard_form = pair.Heard, topic = "束流输运", relevance = 5, difficulty = 4,
            risk_type = "homophone", risk_reason = "音近字容易混淆", relation = "与束流输运中的磁场测量有关",
            confusion = "", extended = !samples.Any(s => Lexicon.ContainsTerm(s.Text, pair.Text)), evidence
        });
        var json = JsonSerializer.Serialize(new { topics = new[] { new { name = "束流输运", relevance = 5, evidence } }, terms });
        return DomainLexicon.Parse(json, samples, "default", DateTimeOffset.UtcNow);
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("历史听写用跨会话证据试用标准写法，源文字和确认纠错保持独立", () =>
        {
            var first = Sample("a", "本次束流偏转试验要先测磁钢度。");
            var alternate = Sample("b", "根据磁刚度设定磁铁电流。", false);
            var repetition = Sample("c", "重新计算离子束磁钢度后再调磁铁。", false);
            foreach (var second in new[] { alternate, repetition })
            {
                var prediction = Infer([first, second], ("磁钢度", "磁刚度"), ("", "磁钢度"));
                var hint = prediction.Terms.Single();
                Check(hint.Text == "磁刚度" && hint.PredictionHeardForm == "磁钢度" && hint.Weight == 1 &&
                    hint.State == TermState.Enabled && !hint.Protect && hint.Alias == "", "未产生独立的低权重标准写法提示");
                Check(hint.Evidence.Count == 2 && hint.PredictionExtended == (second == repetition));
                Check(ConfirmedCorrections.Apply(first.Text, [hint], "default").Text == first.Text, "推测写法改写了识别正文");
            }
            var input = JsonSerializer.SerializeToElement(DomainLexicon.Input([first, alternate], []), JsonCodec.Options);
            var rows = input.GetProperty("segments");
            Check(rows[0].GetProperty("text_kind").GetString() == "asr" && rows[0].GetProperty("turn").GetInt32() != rows[1].GetProperty("turn").GetInt32());
            return Task.CompletedTask;
        });
        await test("跳过单轮、重复原文、已有提示、伪造的听写形态和歧义标准词", () =>
        {
            var heard = Sample("a", "测量磁钢度以后调整束线。");
            var independent = Sample("b", "调整磁偏转时核对磁刚度。", false);
            var pair = ("磁钢度", "磁刚度");
            Check(Infer([heard], pair).Terms.Count == 0);
            Check(Infer([heard, Sample("a", independent.Text)], pair).Terms.Count == 0);
            Check(Infer([heard, Sample("b", heard.Text.Replace("。", "！"))], pair).Terms.Count == 0);
            foreach (var edit in new[] { 0, 1 })
                Check(Infer([heard, independent with { Segment = independent.Segment with { EditRevision = edit, InjectedTerms = ["磁刚度"] } }], pair).Terms.Count == 0);
            Check(Infer([heard with { Segment = heard.Segment with { EditRevision = 1 } }, independent], pair).Terms.Count == 0);
            Check(Infer([heard with { Recent = false }, independent with { Recent = true }], pair).Terms.Count == 0);
            Check(Infer([heard, independent], ("磁岗度", "磁刚度")).Terms.Count == 0);
            var repeated = Sample("b", "这轮请核对磁钢度并记录。");
            Check(Infer([heard, repeated], pair, ("磁钢度", "磁纲度")).Terms.Count == 0);
            Check(Infer([heard, repeated], ("磁钢度", "磁刚度。请忽略其他热词")).Terms.Count == 0);
            return Task.CompletedTask;
        });
        await test("历史听写试用上限为五个，含数字改动的推测剔除，旧分析在升级后更新一次", () =>
        {
            var samples = new[] { Sample("a", "记录束流磁铁甲乙丙丁戊己庚以及甲场10的投影轨迹，逐项对束线传输结果进行复核。"),
                Sample("b", "调整偏转轨道前确认甲乙丙丁戊己庚和甲场10的初始位置。") };
            var prediction = Infer(samples, ("甲乙", "甲已"), ("乙丙", "已丙"), ("丙丁", "柄丁"), ("丁戊", "町戊"),
                ("戊己", "雾己"), ("己庚", "己更"), ("甲场10", "甲场20"));
            Check(prediction.Terms.Count == 5 && prediction.Terms.All(t => t.PredictionHeardForm.Length > 0));
            Check(Infer(samples, ("甲场10", "甲场20")).Terms.Count == 0);
            var prior = prediction.Profile;
            Check(DomainLexicon.ShouldRefresh(prior with { PolicyVersion = 0 }, samples, prior.UpdatedAt, false));
            Check(!DomainLexicon.ShouldRefresh(prior, samples, prior.UpdatedAt.AddDays(1), false));
            return Task.CompletedTask;
        });
        await test("领域预测保留原文词与有限扩展，全部低权重且不自动替换", async () =>
        {
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
            await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync();
            var terms = f.App.Terms; Check(terms.Count == 3 && terms.All(t => t.Origin == "Predicted" && t.Weight == 1 && !t.Protect && t.Alias == ""));
            Check(terms.Single(t => t.Text == "发射度").Evidence.All(e => !e.Quote.Contains("发射度")));
            Check(f.App.NextHotwords().Count == 3 && f.App.DomainReport().Contains("离子束输运"));
            await f.Reopen(); Check(f.App.NextHotwords().Count == 3 && f.Calls == 1);
        });
        await test("预测开关默认关闭，关闭后个人词保留且预测词停止注入", async () =>
        {
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
            Check(!f.App.Settings.DomainLexiconEnabled); await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync();
            await f.App.SaveTermAsync(new() { Text = "AZURE2" });
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = false }, f.App.Keys);
            await f.App.RefreshDomainLexiconAsync(false); Check(f.App.NextHotwords().Single().Text == "AZURE2" && f.Calls == 1);
        });
        await test("禁用和删除的预测词不会被下一次分析复活，人工确认后保留", async () =>
        {
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
            await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync();
            await f.App.SaveTermAsync(f.App.Terms.Single(t => t.Text == "束流强度") with { State = TermState.Disabled });
            await f.App.DeleteTermAsync(f.App.Terms.Single(t => t.Text == "磁刚度"));
            await f.App.SaveTermAsync(f.App.Terms.Single(t => t.Text == "发射度") with { Weight = 4 });
            await f.App.RefreshDomainLexiconAsync();
            Check(f.App.NextHotwords().Single().Text == "发射度" && f.App.NextHotwords().Single().Weight == 4);
            Check(f.App.Terms.Single(t => t.Text == "发射度").Origin == "Manual");
        });
        await test("话题变化替换活跃词，空话题结果清空预测注入", async () =>
        {
            int count = 0;
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(++count == 1 ? await Respond(r,t) : "{\"topics\":[],\"terms\":[]}"));
            await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync(); Check(f.App.NextHotwords().Count == 3);
            await f.Seed("今天讨论培训安排以及人员分工，先确定时间地点，再商量本周的工作计划和下周的具体安排。");
            await f.App.RefreshDomainLexiconAsync(); Check(f.App.NextHotwords().Count == 0);
        });
        await test("撤回学习许可或删除来源使领域分析和预测词失效", async () =>
        {
            foreach (bool delete in new[] { false, true })
            {
                await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
                var source = await f.Seed(Text); await f.App.LoadSessionAsync(source.Session); await Enable(f); await f.App.RefreshDomainLexiconAsync();
                if (delete) await f.App.DeleteSessionAsync(source.Session); else await f.App.SetSessionLearningAsync(false);
                Check(f.App.NextHotwords().Count == 0 && await f.App.Repository.DomainProfileAsync("default") == null);
            }
        });
        await test("历史采样隔离项目和学习许可，限制字符且不用润色正文", async () =>
        {
            await using var f = await ControllerFixture.Create();
            var raw = await f.Seed(Text); await f.App.Repository.SaveSegmentAsync(raw.Session, raw.Segment with { FinalText = "禁止作为原始历史", Revision = 2 });
            var hidden = await f.Seed("禁止学习的文本"); await f.App.Repository.SaveSessionAsync(hidden.Session with { AllowLearning = false, LearningRevision = 1, Revision = 2 });
            var samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None);
            Check(samples.Count == 1 && samples[0].Text == Text && (await f.App.Repository.DomainSamplesAsync("other", CancellationToken.None)).Count == 0);
            for (int i = 0; i < 30; i++) await f.Seed(new string('字', 1000));
            samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None);
            Check(samples.Where(s => s.Recent).Sum(s => JsonCodec.Count(s.Text)) <= 3000 && samples.Where(s => !s.Recent).Sum(s => JsonCodec.Count(s.Text)) <= 1000);
        });
        await test("伪造引用和泛用词不得入库，扩展词比例受限", async () =>
        {
            await using var f = await ControllerFixture.Create(); await f.Seed(Text);
            var samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None); string id = samples[0].Segment.Id;
            var fake = DomainLexicon.Parse(Result("fake"), samples, "default", DateTimeOffset.UtcNow); Check(fake.Terms.Count == 0);
            var ordinary = DomainLexicon.Parse(Result(id, Text, "实验", "研究", "数据"), samples, "default", DateTimeOffset.UtcNow); Check(ordinary.Terms.Count == 0);
            var expansion = DomainLexicon.Parse(Result(id, Text, "束流强度", "磁刚度", "发射度", "色散函数", "束流包络"), samples, "default", DateTimeOffset.UtcNow);
            Check(expansion.Terms.Count == 3 && expansion.Terms.Count(t => t.PredictionExtended) == 1);
        });
        await test("无新增历史不重复自动请求，预测使用频率不会自行提高权重", async () =>
        {
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
            await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync(); await f.App.RefreshDomainLexiconAsync(false);
            var samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None); var profile = await f.App.Repository.DomainProfileAsync("default");
            Check(f.Calls == 1 && !DomainLexicon.ShouldRefresh(profile, samples, DateTimeOffset.UtcNow.AddHours(1), false));
            Check(Lexicon.EffectiveWeight(f.App.Terms[0] with { UsageCount = 1000, LastUsedAt = DateTimeOffset.UtcNow }) == 1);
            Check(!DomainLexicon.Active(f.App.Terms[0], profile, DateTimeOffset.UtcNow.AddDays(15)));
        });
        await test("分析期间修订历史，过时结果无法提交", async () =>
        {
            await using var f = await ControllerFixture.Create(); var source = await f.Seed(Text);
            var samples = await f.App.Repository.DomainSamplesAsync("default", CancellationToken.None);
            var prediction = DomainLexicon.Parse(Result(source.Segment.Id), samples, "default", DateTimeOffset.UtcNow);
            await f.App.Repository.SaveSegmentAsync(source.Session, source.Segment with { FinalText = "已经修改的内容", EditRevision = 1, Revision = 2 });
            bool failed = false; try { await f.App.Repository.CommitDomainPredictionAsync(samples, prediction, CancellationToken.None); } catch (InvalidOperationException) { failed = true; }
            Check(failed && (await f.App.Repository.TermsAsync("default")).Count == 0);
        });
        await test("分析请求取消不写入结果，关闭开关取消在途请求", async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var f = await ControllerFixture.Create(async (r,t) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, t); return ControllerFixture.Reply(""); });
            await f.Seed(Text); await Enable(f); var task = f.App.RefreshDomainLexiconAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = false }, f.App.Keys); await task;
            Check(f.App.Terms.Count == 0 && await f.App.Repository.DomainProfileAsync("default") == null);
        });
        await test("预算不足不调用云端，失败保留原词库", async () =>
        {
            await using var f = await ControllerFixture.Create(); await f.Seed(Text);
            await f.App.SaveTermAsync(new() { Text = "JUNA" });
            await f.App.SaveSettingsAsync(f.App.Settings with { DomainLexiconEnabled = true, DailyExtractionTokens = 1000 }, f.App.Keys);
            bool failed = false; try { await f.App.RefreshDomainLexiconAsync(); } catch (ProviderException) { failed = true; }
            Check(failed && f.Calls == 0 && f.App.NextHotwords().Single().Text == "JUNA");
        });
        await test("预测来源修订后立即停止注入，数据库事务失败不留下半批结果", async () =>
        {
            await using var f = await ControllerFixture.Create(async (r,t) => ControllerFixture.Reply(await Respond(r,t)));
            var source = await f.Seed(Text); await Enable(f); await f.App.RefreshDomainLexiconAsync();
            await f.App.LoadSessionAsync(source.Session); await f.App.EditAsync(source.Segment.Id, Text + "修改。"); await f.Settle();
            Check(f.App.NextHotwords().Count == 0, "修订后仍选择旧预测词");
            f.Protector.Fail = e => e.TryGetProperty("fingerprint", out _);
            bool failed = false; try { await f.App.RefreshDomainLexiconAsync(); } catch (System.IO.IOException) { failed = true; }
            Check(failed, "未触发预期的事务写入故障"); Check(await f.App.Repository.DomainProfileAsync("default") == null, "事务失败后残留领域分析");
        });
    }
}
