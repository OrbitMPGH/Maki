namespace Maki.Api.Jobs;

[DisallowConcurrentExecution]
public class UpscalerIdleUnloadJob(
    OnnxPageUpscaler upscaler, PageTextReader ocr, CreditNoticeStore? creditNotices = null, CreditBank? creditBank = null,
    ReaderCreditsCache? readerCredits = null) : IJob {
    public static readonly JobKey Key = new("upscaler-idle-unload");
    public static readonly TimeSpan IdleWindow = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan CreditIdleWindow = TimeSpan.FromMinutes(5);
    public Task Execute(IJobExecutionContext context) {
        var released = upscaler.ReleaseIfIdle(IdleWindow) > 0;
        released |= ocr.ReleaseIfIdle(PageTextReader.IdleWindow);
        released |= creditNotices?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= creditBank?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= readerCredits?.ReleaseIfIdle(CreditIdleWindow) ?? false;
        released |= CreditGroupsService.ReleaseMeasureIfIdle(CreditIdleWindow);
        if (released) {
            // CollectAndTrim compacts LOH left by upscale/OCR bursts and hands freed glibc arenas back.
            NativeHeap.CollectAndTrim();
        }
        return Task.CompletedTask;
    }
}
