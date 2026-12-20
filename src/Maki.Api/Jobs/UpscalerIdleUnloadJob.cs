namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class UpscalerIdleUnloadJob(
    OnnxPageUpscaler upscaler, PageTextReader ocr, CreditNoticeStore? creditNotices = null, CreditBank? creditBank = null,
    ReaderCreditsCache? readerCredits = null) : IJob {
    public static readonly JobKey Key = new("upscaler-idle-unload");
    public static readonly TimeSpan IdleWindow = Mins(3);
    public static readonly TimeSpan CreditIdleWindow = Mins(5);
    public Task Execute(IJobExecutionContext context) {
        var released = upscaler.ReleaseIfIdle(IdleWindow) > 0;
        released |= ocr.ReleaseIfIdle(PageTextReader.IdleWindow);
        released |= creditNotices?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= creditBank?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= readerCredits?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= CreditGroupsService.ReleaseMeasureIfIdle(CreditIdleWindow);
        if (released) {

            NativeHeap.CollectAndTrim();
        }
        return Task.CompletedTask;
    }
}
