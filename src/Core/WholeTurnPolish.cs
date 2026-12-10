using System.Text;

namespace RealtimeTranscription.Core;

public record WholePolishWork(string SessionId,long Generation,long Operation,long Deadline,string Raw,string[] ProtectedTerms)
{
    public bool SmartPunctuationEnabled { get; init; } = true;
    public string PreviousContext { get; init; } = "";
    public UserHabitProfile? HabitProfile { get; init; }
    // DeepSeek non-thinking mode enforces an 8,192 max_tokens ceiling.
    public int MaxTokens=>Math.Clamp(Encoding.UTF8.GetByteCount(Raw)+512,1536,8192);
}

public sealed partial class TranscriptEngine
{
    public WholePolishWork? BeginWholePolish(bool enabled,string[] protectedTerms,bool smartPunctuation=true,string previousContext="",UserHabitProfile? habitProfile=null)
    {
        if(tasks.Count==0||tasks.Values.Any(t=>!t.Sealed))throw new InvalidOperationException("收齐尾句后才能润色全文。");
        if(Session.WholePolishState!="None")return null;
        string raw=TranscriptText.Render(Segments);
        bool complete=Session.Gaps.Count==0&&!Segments.Any(s=>s.AsrState==AsrState.Unresolved);
        bool locked=Segments.Any(s=>s.UserLocked);
        bool eligible=enabled&&complete&&raw.Length>0&&JsonCodec.Count(raw)<=PolishRules.MaxTextLength&&!locked;
        if(!eligible&&complete&&!locked&&raw.Length>0&&habitProfile!=null)
        {
            string habitFormatted=PolishRules.ApplyPersonalHabits(raw,protectedTerms,habitProfile);
            if(habitFormatted!=raw)
            {
                Session=Session with{WholePolishState="Completed",WholePolishText=habitFormatted,WholePolishReason="本地习惯微调",WholePolishOperation=Session.WholePolishOperation+1,Revision=Session.Revision+1};
                return null;
            }
        }
        Session=Session with{WholePolishState=eligible?"Waiting":"Fallback",WholePolishReason=!complete?"识别未完整结束，保留确认原文":!enabled?"全文润色未启用":raw.Length==0?"没有正文":eligible?"正在润色本次完整输入":"全文超出处理范围，保留完整原文",WholePolishOperation=Session.WholePolishOperation+1,Revision=Session.Revision+1};
        if(!eligible)return null;
        int timeout=Math.Clamp(15000+JsonCodec.Count(raw)*6,20000,120000);
        return new(Session.Id,Session.Generation,Session.WholePolishOperation,clock()+timeout,raw,protectedTerms)
        {
            SmartPunctuationEnabled=smartPunctuation,
            PreviousContext=previousContext,
            HabitProfile=habitProfile
        };
    }
    public bool IsCurrent(WholePolishWork work)=>Session.Id==work.SessionId&&Session.Generation==work.Generation&&Session.WholePolishOperation==work.Operation&&Session.WholePolishState=="Waiting";
    public bool CompleteWholePolish(WholePolishWork work,string? candidate,string? error=null)
    {
        if(!IsCurrent(work))return false;
        ValidationResult check;
        try{check=candidate is null||clock()>=work.Deadline?new ValidationResult(false,work.Raw,error??"全文润色超时，保留原文"):PolishRules.Validate(work.Raw,candidate,work.ProtectedTerms,work.SmartPunctuationEnabled,work.HabitProfile);}
        catch(System.Text.RegularExpressions.RegexMatchTimeoutException){check=new(false,work.Raw,"全文校验超时，保留原文");}
        if(!check.Accepted&&work.HabitProfile!=null)
        {
            string habitFallback=PolishRules.ApplyPersonalHabits(work.Raw,work.ProtectedTerms,work.HabitProfile);
            if(habitFallback!=work.Raw)
            {
                Session=Session with{WholePolishState="Completed",WholePolishText=habitFallback,WholePolishReason=check.Reason,Revision=Session.Revision+1};
                return true;
            }
        }
        Session=Session with{WholePolishState=check.Accepted?"Completed":"Fallback",WholePolishText=check.Accepted?check.Text:"",WholePolishReason=check.Reason,Revision=Session.Revision+1};
        return true;
    }
}
