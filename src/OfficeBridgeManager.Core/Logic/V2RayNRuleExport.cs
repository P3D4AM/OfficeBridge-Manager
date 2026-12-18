using System.Text.Json;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Client-side routing rule the office users paste into their V2RayN
/// settings so requests for the office domain travel through their existing
/// proxy profile. The rule references ONLY the user's own domain — no
/// credentials, no UUIDs and no profile changes ever leave this export.
/// </summary>
public static class V2RayNRuleExport
{
    /// <summary>Builds the routing-rule JSON for the given domain.</summary>
    public static string BuildRoutingRuleJson(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            throw new ArgumentException("دامنه برای ساخت قانون مسیریابی لازم است.", nameof(domain));
        }

        var rule = new
        {
            type = "field",
            domain = new[] { $"full:{domain.Trim()}" },
            outboundTag = Constants.WellKnown.V2RayNExportOutboundTag,
        };

        return JsonSerializer.Serialize(rule, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Short Persian guide shown next to the exported rule.</summary>
    public const string V2RayNImportGuide = """
        راهنمای کوتاه واردکردن قانون در V2RayN:
        1. در V2RayN به بخش «تنظیمات مسیریابی» (Routing) بروید.
        2. قانون جدیدی از نوع «field» بسازید یا JSON بالا را در حالت ویرایش پیشرفته اضافه کنید.
        3. دامنه office (full:<دامنه>) باید به outboundTag با نام «proxy» (پروفایل فعال شما) ارسال شود.
        4. کدام پروفایل استفاده می‌شود را خودتان انتخاب کرده‌اید؛ نرم‌افزار هیچ پروفایلی را تغییر نمی‌دهد.
        """;
}
