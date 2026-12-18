using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Persian titles/descriptions of the 20 integration stages — the exact
/// roadmap the user follows in the Sanaei-integration mode.
/// </summary>
public static class IntegrationStageCatalog
{
    public sealed record StageInfo(
        IntegrationStageId Id,
        string Title,
        string Description,
        bool RequiresUserAction);

    public static readonly IReadOnlyList<StageInfo> All = new List<StageInfo>
    {
        new(IntegrationStageId.WindowsOsDetect, "شناسایی ویندوز و دسترسی مدیریتی",
            "بررسی ویندوز، معماری ۶۴ بیتی و اجرا با دسترسی Administrator.", false),
        new(IntegrationStageId.XrayPathDetect, "شناسایی Xray مستقل ویندوز",
            "یافتن xray.exe نصب‌شده توسط V2RayN روی این سیستم.", false),
        new(IntegrationStageId.VpsDetailsValidation, "اعتبارسنجی تنظیمات VPS و دامنه",
            "بررسی صحت IP، پورت‌ها، دامنه، Inbound انتخابی و مسیرها.", false),
        new(IntegrationStageId.SshConnect, "اتصال امن SSH و تأیید Host Key",
            "برقراری اتصال رمزنگاری‌شده SSH و تأیید اثر انگشت کلید میزبان.", true),
        new(IntegrationStageId.VpsOsPrerequisites, "شناسایی سیستم‌عامل VPS",
            "کنترل Debian، systemd، openssl و باینری Xray روی سرور.", false),
        new(IntegrationStageId.SanaeiDetection, "شناسایی سنایی / X-UI و نسخه‌ها",
            "تشخیص نسخه پنل، نسخه Xray Core و ساختار پایگاه داده (فقط‌خواندنی).", false),
        new(IntegrationStageId.SanaeiInboundReview, "بررسی Inboundهای موجود",
            "فهرست Inboundهای فعال پنل همراه با پورت، پروتکل و تعداد کاربران.", false),
        new(IntegrationStageId.SanaeiInboundSelection, "بررسی Inbound انتخابی کاربران",
            "تأیید اینکه Inbound انتخاب‌شده واقعاً در پنل موجود و فعال است.", false),
        new(IntegrationStageId.PortalPortAvailability, "بررسی Portal و پورت‌های موردنیاز",
            "کنترل آزاد بودن پورت‌های عمومی Portal و Tunnel روی VPS.", false),
        new(IntegrationStageId.TlsCertificateInspection, "بررسی و اعتبارسنجی گواهی Portal",
            "خوانایی، انقضا، SAN و تطابق گواهی TLS با کلید خصوصی.", false),
        new(IntegrationStageId.WindowsInternalServiceConnectivity, "بررسی دسترسی ویندوز به سرویس داخلی",
            "تست اتصال TCP از این ویندوز به سرویس داخلی شبکه دفتر.", false),
        new(IntegrationStageId.DomainDnsCheck, "بررسی DNS دامنه",
            "حل رکوردهای A و AAAA دامنه از سمت ویندوز.", false),
        new(IntegrationStageId.DnsPointingCheck, "تأیید اشاره دامنه به VPS",
            "مقایسه رکوردهای DNS با آدرس VPS و بررسی پورت 80 برای HTTP-01.", false),
        new(IntegrationStageId.XuiMergePreview, "پیش‌نمایش تغییرات X-UI",
            "ساخت کاندید قالب Xray و اعتبارسنجی آن با xray run -test.", false),
        new(IntegrationStageId.CaddyFirewallPreview, "پیش‌نمایش Caddy و Firewall",
            "ساخت کاندید Caddyfile، اعتبارسنجی caddy validate و برنامه فایروال (Dry Run).", false),
        new(IntegrationStageId.DiffSummaryConfirmation, "نمایش Diff و خلاصه عملیات",
            "نمایش همه تغییرات (قالب، Caddy، فایروال) با جزئیات برای بررسی شما.", false),
        new(IntegrationStageId.UserApproval, "تأیید صریح کاربر",
            "اخذ تأیید نهایی و تأیید جداگانه برای بازراه‌اندازی سرویس x-ui.", true),
        new(IntegrationStageId.BackupAndApplyChanges, "پشتیبان‌گیری و اعمال تغییرات",
            "تهیه پشتیبان (SQLite Backup API / Caddyfile / iptables-save) و اعمال تراکنشی همه تغییرات.", false),
        new(IntegrationStageId.BridgeInstallation, "نصب و راه‌اندازی Bridge",
            "کپی xray.exe، نوشتن کانفیگ Bridge، ثبت Task Scheduler و اجرای آن.", false),
        new(IntegrationStageId.EndToEndTest, "آزمون نهایی End-to-End",
            "ارسال درخواست HTTP از VPS به سرویس داخلی از مسیر کامل معماری.", false),
    };

    public static StageInfo For(IntegrationStageId id) => All.First(s => s.Id == id);

    public static string TitleOf(IntegrationStageId id) => For(id).Title;
}
