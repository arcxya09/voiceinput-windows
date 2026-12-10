using Microsoft.UI.Xaml;
using RealtimeTranscription.Core;
namespace RealtimeTranscription.Desktop;
public partial class MainWindow
{
    private bool VocabularyVisible => !shuttingDown && !closed && AppWindow.IsVisible && VocabularyPage?.Visibility == Visibility.Visible;

    private void RefreshVisibleVocabulary()
    {
        if (!VocabularyVisible) return;
        RefreshTerms();
        _ = Safe(RefreshCorrections);
    }

    private static string HotwordStateText(string state)=>state switch{"Sent"=>"已提交","Prepared"=>"待提交","Disabled"=>"词库关闭","Failed"=>"启动失败","Unavailable"=>"本地记忆不可用",_=>"无快照"};
    private async void LexiconReport_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>await Dialogs.TextAsync(this,"本轮词库使用",await controller.LexiconReportAsync()));
    private async void NextHotwords_Click(object sender,RoutedEventArgs e)
    {
        var chosen=controller.NextHotwords();
        await Dialogs.TextAsync(this,"下一轮热词",$"下一轮将提交 {chosen.Count} 个热词（L0 活跃上限 200 个，含最多 25 个领域/易混/试用保底席位）。\n"+
            (controller.Settings.DynamicLexicon?"L1 核心词与 L2 试用词按指数时间衰减热度公平竞争；跨会话实证易混词权重 2–3，普通扩展预测词权重 1，未置顶短英文缩写上限 3。":"动态调整已关闭，使用手动权重。")+
            "\n统计按当前项目的不同会话计数，起录与上屏均从内存预编译快照 O(1) 直取。\n\n"+string.Join("\n",chosen.Select((t,i)=>$"{i+1}. [{t.TierLabel}] {t.Text}    实际权重 {t.Weight}    使用 {t.UsageCount} / 人工纠正 {t.CorrectionCount}")));
    }
    private async void HabitReport_Click(object sender,RoutedEventArgs e)=>await Safe(async()=>
    {
        var h=controller.HabitProfile;
        var activeFillers=h.ActiveStarterFillers();
        var blockedFillers=h.BlockedFillers.OrderBy(x=>x).ToArray();
        var lines=new List<string>
        {
            $"状态：{(controller.Settings.AdaptiveLearningEnabled ? "已启用（全程普通用户权限，不读取外部进程名）" : "已关闭")}",
            $"摘要：{h.SummaryText}",
            "",
            $"1. 句末标点习惯：短句加句号指数计数 {h.ShortPeriodAdded:F1} / 删句号 {h.ShortPeriodRemoved:F1}；中短单句(13–26字)删句号 {h.MediumPeriodRemoved:F1} / 留句号 {h.MediumPeriodAdded:F1} → 当前自动省略句号上限：{h.EffectiveMaxOmitRunes()} 字",
            $"2. 中英混排空格：加空格指数计数 {h.CjkLatinSpaceAdded:F1} / 删空格 {h.CjkLatinSpaceRemoved:F1}（需 ≥5 次且一致性 ≥80% 激活，自动排除 20ms/100mA/4H-SiC/A股 等紧贴量纲）",
            $"3. 已激活本地瞬时清理口头禅：{(activeFillers.Length == 0 ? "仅内置「嗯，」「呃，」" : string.Join("、", activeFillers.Select(f => $"「{f}」")))}",
            $"4. 已永久屏蔽的口头禅：{(blockedFillers.Length == 0 ? "无" : string.Join("、", blockedFillers.Select(f => $"「{f}」")))}"
        };
        if(activeFillers.Length>0)
        {
            if(await Dialogs.ConfirmAsync(this,"个人习惯画像",string.Join("\n",lines)+"\n\n是否屏蔽最近习得的口头禅自动清理项「"+activeFillers[^1]+"」？","永久屏蔽该项"))
            {
                await controller.BlockHabitFillerAsync(activeFillers[^1]);
                RefreshVisibleVocabulary();
            }
            return;
        }
        await Dialogs.TextAsync(this,"个人习惯画像",string.Join("\n",lines));
    });
    private async void ResetHabitProfile_Click(object sender,RoutedEventArgs e)=>await Manage(async()=>
    {
        if(!await Dialogs.ConfirmAsync(this,"重置习惯画像","重置本项目的句末标点、中英混排空格与个人口头禅习惯统计？已有词库词条不受影响。","重置"))return;
        await controller.ResetHabitProfileAsync();
        RefreshVisibleVocabulary();
    });
    private async void DomainRefresh_Click(object sender, RoutedEventArgs e) => await Safe(async () =>
    {
        var settings = controller.Settings;
        if (!settings.SaveMemory || !settings.AllowLearning || !settings.DomainLexiconEnabled)
        {
            ShowSettings(LexiconSettingsTab);
            var missing = !settings.SaveMemory ? MemoryBox : !settings.AllowLearning ? LearningBox : DomainLexiconBox;
            missing.Focus(FocusState.Programmatic);
            return;
        }
        if (controller.Keys.DeepSeekKey.Length == 0)
        {
            ShowSettings(ServiceSettingsTab);
            DeepSeekKeyBox.Focus(FocusState.Programmatic);
            return;
        }
        await controller.RefreshDomainLexiconAsync();
    });

    private async void TermEvidence_Click(object sender, RoutedEventArgs e) => await Safe(async () =>
    {
        if (TermsGrid.SelectedItems.Count != 1 || TermsGrid.SelectedItems[0] is not TermData term)
            throw new InvalidOperationException("请选择一个词条查看来源。");
        var lines = new List<string> { $"词条　{term.Text}", $"来源　{term.OriginLabel}" };
        if (term.Alias.Length > 0) lines.Add($"旧写法　{term.Alias}");
        if (term.GenerationRequirement.Length > 0) lines.Add($"生成要求　{term.GenerationRequirement}");
        if (term.PredictionTopic.Length > 0)
        {
            lines.Add("");
            if (term.PredictionHeardForm.Length > 0)
            {
                lines.Add($"实际识别片段中出现　{term.PredictionHeardForm}");
                lines.Add($"DeepSeek 推测的写法　{term.Text}");
            }
            else
            {
                lines.Add(term.PredictionExtended ? "根据历史话题扩展" : "词条出现在引用的历史片段中");
                if (term.PredictionConfusion.Length > 0) lines.Add($"预测的易混写法　{term.PredictionConfusion}");
            }
            lines.Add($"话题　{term.PredictionTopic}");
            lines.Add($"易混原因　{term.PredictionReason}");
            lines.Add($"历史关联　{term.PredictionRelation}");
            lines.Add($"模型估计　相关度 {term.PredictionRelevance}/5，识别难度 {term.PredictionDifficulty}/5");
        }
        foreach (var evidence in term.Evidence)
        {
            lines.Add("");
            lines.Add($"“{evidence.Quote}”");
            lines.Add($"会话 {evidence.SessionId} · 片段 {evidence.SegmentId}（原文版本 {evidence.SourceRevision}，编辑版本 {evidence.EditRevision}）");
        }
        await Dialogs.TextAsync(this, "词条来源", string.Join("\n", lines));
    });
    private async void DomainReport_Click(object sender,RoutedEventArgs e)=>await Safe(()=>Dialogs.TextAsync(this,"智能领域词库",controller.DomainReport()));
    private async void CorrectionEnableReplacement_Click(object sender,RoutedEventArgs e)=>await Safe(()=>WithCorrection(async candidate=>
    {
        var term=controller.Terms.FirstOrDefault(t=>t.Id==candidate.TermId);
        if(term==null)throw new InvalidOperationException("请先确认学习该词条。");
        string original=candidate.LearnedAlias.Length>0?candidate.LearnedAlias:candidate.Original;
        if(await Dialogs.ConfirmAsync(this,"启用自动纠正",$"后续语音输入中，将确认的旧写法“{original}”纠正为“{term.Text}”？\n原始识别文本会保留。数字、否定或歧义映射会跳过。","启用"))
            await controller.SetAutomaticCorrectionAsync(candidate,true);
    }));
    private async void CorrectionDisableReplacement_Click(object sender,RoutedEventArgs e)=>await Safe(()=>WithCorrection(c=>controller.SetAutomaticCorrectionAsync(c,false)));
}

