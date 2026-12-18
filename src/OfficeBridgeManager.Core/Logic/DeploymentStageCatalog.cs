using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// The 18 wizard steps with Persian titles/descriptions — the exact roadmap
/// the user follows during first setup.
/// </summary>
public static class DeploymentStageCatalog
{
    public sealed record StageInfo(
        DeploymentStageId Id,
        string Title,
        string Description,
        bool RequiresUserAction);

    public static readonly IReadOnlyList<StageInfo> All = new List<StageInfo>
    {
        new(DeploymentStageId.WindowsOsDetect, "شناسایی ویندوز و نسخه سیستم‌عامل",
            "بررسی ویندوز، معماری ۶۴ بیتی و دسترسی مدیریتی برنامه.", false),
        new(DeploymentStageId.XrayPathDetect, "شناسایی مسیر Xray نصب‌شده در V2RayN",
            "یافتن فایل xray.exe نصب‌شده توسط V2RayN روی این سیستم.", false),
        new(DeploymentStageId.LocalXrayVersion, "بررسی نسخه Core ویندوز",
            "خواندن نسخه Xray ویندوز و محاسبه SHA256 فایل.", false),
        new(DeploymentStageId.VpsDetailsValidation, "اعتبارسنجی اطلاعات VPS",
            "بررسی صحت IP، پورت‌ها، مسیرها و تنظیمات واردشده.", false),
        new(DeploymentStageId.SshConnect, "اتصال امن SSH",
            "برقراری اتصال رمزنگاری‌شده SSH به سرور ایران.", false),
        new(DeploymentStageId.HostKeyConfirmation, "تأیید اثر انگشت کلید میزبان",
            "نمایش اثر انگشت کلید میزبان و ثبت تصمیم شما (در صورت ناشناخته بودن).", true),
        new(DeploymentStageId.VpsOsPrerequisites, "بررسی سیستم‌عامل و پیش‌نیازهای VPS",
            "کنترل Debian، systemd، openssl و باینری Xray روی سرور.", false),
        new(DeploymentStageId.VpsPortAvailability, "بررسی آزاد بودن پورت‌های موردنیاز",
            "کنترل آزاد بودن پورت‌های Portal و Tunnel روی VPS.", false),
        new(DeploymentStageId.TlsCertificateInspection, "بررسی گواهی TLS و کلید خصوصی",
            "خوانایی، انقضا، SAN و تطابق گواهی با کلید خصوصی.", false),
        new(DeploymentStageId.WindowsInternalServiceConnectivity, "بررسی دسترسی ویندوز به CRM",
            "تست اتصال TCP از این ویندوز به سرور CRM دفتر.", false),
        new(DeploymentStageId.UuidGeneration, "تولید UUID",
            "تولید یا بازیابی شناسه یکسان دو سمت تونل.", false),
        new(DeploymentStageId.ConfigGeneration, "تولید کانفیگ دو سمت",
            "ساخت کانفیگ Portal و Bridge با محدودسازی مقصد به CRM.", false),
        new(DeploymentStageId.DeploymentSummary, "نمایش خلاصه نهایی تنظیمات",
            "نمایش کامل تنظیمات و کانفیگ‌ها برای تأیید نهایی شما.", true),
        new(DeploymentStageId.ConfigValidation, "اعتبارسنجی کانفیگ‌ها",
            "اجرای xray run -test روی کانفیگ هر دو سمت.", false),
        new(DeploymentStageId.BackupPreparation, "تهیه نسخه پشتیبان",
            "پشتیبان‌گیری از وضعیت فعلی (در صورت وجود) پیش از هر تغییری.", false),
        new(DeploymentStageId.PortalInstallation, "نصب Portal",
            "نوشتن کانفیگ و سرویس systemd اختصاصی و راه‌اندازی آن روی VPS.", false),
        new(DeploymentStageId.BridgeInstallation, "نصب Bridge",
            "کپی xray.exe، نوشتن کانفیگ، ساخت Task Scheduler و اجرای Bridge.", false),
        new(DeploymentStageId.EndToEndTest, "اجرای تست End-to-End",
            "ارسال درخواست HTTP از VPS به CRM و بررسی پاسخ (کد 302 موفق است).", false),
    };

    public static StageInfo For(DeploymentStageId id) => All.First(s => s.Id == id);

    public static string TitleOf(DeploymentStageId id) => For(id).Title;
}
