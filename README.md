# OfficeBridge Manager

<div dir="rtl">

**نسخه 0.2.0 — آزمایشی (v0.2.0-test.1)**

ابزار ویندوزی حرفه‌ای برای **نصب، مدیریت، عیب‌یابی، بازیابی و نگهداری دسترسی امن به سرویس‌های شبکه داخلی دفتر از طریق VPS اینترنتی** — بدون اجرای دستی دستورات Linux و PowerShell. محصول عمومی است و روی **VPS، شبکه داخلی، دامنه و پنل سنایی خودِ کاربر** کار می‌کند؛ هیچ مقدار شخصی در کد، مستندات یا تست‌ها وجود ندارد.

دو معماری عملیاتی پشتیبانی می‌شود:

```
حالت ۱ — Portal اختصاصی (v0.1.0):
Internet → VPS (Xray Office Portal) → VLESS Reverse Tunnel/TLS → Windows OfficeBridge → سرویس داخلی

حالت ۲ — یکپارچه‌سازی با Inbound موجود سنایی (v0.2.0):
کاربران مجاز V2RayN → Inbound فعلی سنایی (X-UI) → Rule دامنه
   → Outbound office-crm → Caddy داخلی HTTPS :8443 → Portal :18080 → Windows OfficeBridge → سرویس داخلی
```

| | |
|---|---|
| زبان و چارچوب | C# / .NET 10 / WPF (MVVM) |
| طراحی | WPF UI (Fluent) + فونت Vazirmatn + راست‌به‌چپ + دارک/لایت |
| ارتباط | SSH.NET (SSH + SFTP) با Host Key Pinning |
| سریال‌سازی | System.Text.Json |
| لاگ | Serilog + سیستم تشخیص راه‌اندازی (Startup Diagnostics) |
| رمزهای محرمانه | Windows DPAPI (LocalMachine) |
| تست | xUnit — ۲۰۱ تست (کانفیگ، ادغام سنایی، Caddy، فایروال، Migration، Rollback و…) |

---

## امکانات (v0.2.0)

- **دو حالت اتصال**: Portal اختصاصی (حالت کامل v0.1.0) و **یکپارچه‌سازی با Inbound موجود سنایی** — کاربران فعلی با همان پروفایل و Credential خودشان، بدون هیچ تغییر در UUIDها.
- **داشبورد ۱۳ جزئی** — وضعیت لحظه‌ای همه اجزا (SSH، Portal، Bridge، Task Scheduler، پنل سنایی، Inbound انتخابی، Outbound/Routing، Caddy، گواهی TLS داخلی، فایروال IPv4/IPv6، قوانین دائمی فایروال، سرویس داخلی و End-to-End).
- **ویزارد دو مسیره** — ۱۸ مرحله‌ای Portal اختصاصی یا ۲۰ مرحله‌ای یکپارچه‌سازی؛ تشخیص سنایی، فهرست و **انتخاب Inbound** با تأیید شما، بررسی DNS، پیش‌نمایش Diff (X-UI + Caddy + فایروال)، تأیید صریح، پشتیبان‌گیری و اعمال با بازگردانی کامل.
- **ماژول Caddy** — مدیریت HTTPS داخلی روی Loopback با صدا/تمدید خودکار گواهی ACME (HTTP-01 روی پورت 80)؛ فقط بلوک مدیریت‌شده خود محصول تغییر می‌کند.
- **ماژول فایروال** — مسدودسازی 443 عمومی در IPv4+IPv6 با قاعده اختصاصی Commentدار، Idempotent، با Backup/مقایسه/ذخیره دائمی و Dry Run؛ بدون Flush و بدون تغییر Policy.
- **قانون مسیریابی V2RayN قابل Export** — JSON آماده کپی/ذخیره برای کاربران نهایی؛ هیچ پروفایلی تغییر نمی‌کند.
- **تشخیص و عیب‌یابی**، **گزارش عملیات**، **نسخه‌های پشتیبان** و **تنظیمات** — همان کیفیت v0.1.0.
- **سیستم تشخیص راه‌اندازی** — لاگ مرحله‌به‌مرحله Startup در `%LOCALAPPDATA%\OfficeBridgeManager\Logs` با Stack Trace کامل برای هر خرابی.

## ایمنی عملیات روی VPS (خیلی مهم)

برنامه **مطلقاً** به منابع زیر دست نمی‌زند:

- `/usr/local/x-ui/bin/config.json` و `x-ui.service` (پنل فعلی) — تغییر پایدار فقط از طریق رکورد `xrayTemplateConfig` DB و با تراکنش + پشتیبان SQLite Backup API.
- DFR، strongSwan، IPsec، تونل فعلی سرور، Ruleهای فایروال موجود.

مسیرهای اختصاصی محصول: `/etc/xray-office/`، `xray-office-portal.service`، `/var/log/xray-office/` و پشتیبان‌ها در `/var/backups/officebridge/`.

ترتیب هر تغییر: **بررسی مالکیت/اسکیما ← پشتیبان ← اعتبارسنجی (`xray run -test` / `caddy validate`) ← نمایش Diff ← تأیید صریح شما ← اعمال تراکنشی ← بررسی ← بازگردانی خودکار در صورت شکست**. بازراه‌اندازی سرویس‌های زنده (x-ui) فقط با تأیید صریح انجام می‌شود. لاگ‌ها و گزارش‌ها هرگز Secret، UUID یا رمز ندارند.

در سمت ویندوز، دسترسی شبکه Bridge با `finalRules` در Freedom **فقط به TCP همان IP و پورت سرویس داخلی** محدود است (سازگار با Xray ≥ 26.5.3).

## شروع سریع

1. ویندوز 10/11 x64؛ V2RayN (با Xray ≥ 26.11.9) نصب‌شده؛ دسترسی Administrator.
2. برنامه را نصب/اجرا کنید (نصب‌کننده Inno Setup یا خروجی مستقل win-x64).
3. در صفحه **تنظیمات** مشخصات خودتان را وارد کنید: IP VPS، SSH، مسیر گواهی، IP/پورت سرویس داخلی، و در حالت یکپارچه‌سازی: **دامنه** و (اختیاری) Inbound.
4. به **ویزارد راه‌اندازی** بروید، حالت را انتخاب کنید و «شروع راه‌اندازی» را بزنید.
5. در حالت یکپارچه‌سازی، فهرست Inboundها از پنل شما خوانده می‌شود و از شما پرسیده می‌شود کاربران فعلی کدام Inbound را استفاده می‌کنند.
6. پیش‌نمایش Diff را بررسی، تأیید کنید؛ در پایان تست End-to-End (پاسخ HTTP 2xx/3xx؛ 302 رفتار بهینه است) نشان می‌دهد زنجیره کار می‌کند.
7. برای کاربران V2RayN، قانون مسیریابی عمومی را از صفحه تنظیمات Export کنید.

## مستندات

| سند | موضوع |
| --- | --- |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | معماری کامل دو حالت |
| [docs/INSTALL.md](docs/INSTALL.md) | پیش‌نیازها و نصب |
| [docs/USAGE.md](docs/USAGE.md) | استفاده روزمره |
| [docs/SECURITY.md](docs/SECURITY.md) | مدل امنیتی و محدودسازی‌ها |
| [docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md) | عیب‌یابی |
| [docs/SANAEI-INTEGRATION.md](docs/SANAEI-INTEGRATION.md) | یکپارچه‌سازی با X-UI (Backup/تراکنش/Rollback) |
| [docs/FIREWALL-AND-CADDY.md](docs/FIREWALL-AND-CADDY.md) | Caddy، ACME، پورت‌ها و فایروال |
| [docs/RELEASE_PRIVACY_CHECKLIST.md](docs/RELEASE_PRIVACY_CHECKLIST.md) | چک‌لیست حریم خصوصی انتشار عمومی |

## توسعه و Build

```
dotnet restore OfficeBridgeManager.sln
dotnet build  OfficeBridgeManager.sln -c Release
dotnet test   OfficeBridgeManager.sln -c Release
dotnet publish src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj -c Release -r win-x64 --self-contained true
```

معماری کد: `Core` (منطق و مدل) / `Infrastructure` (SSH، استقرار، Windows) / `App` (WPF MVVM).

## ارزش‌های عمومی مستندات و تست‌ها

| مورد | مقدار نمونه |
| --- | --- |
| VPS | 203.0.113.10 |
| سرویس داخلی | 192.168.10.20:8080 (Internal Web Service) |
| دامنه | office.example.com |
| گواهی | /etc/ssl/officebridge/fullchain.pem |

این مقادیر فقط نمونه‌اند؛ نسخه عمومی هیچ مقدار پیش‌فرض شخصی ندارد و همه مقادیر حساس در اولین اجرا از کاربر پرسیده می‌شوند.

</div>
