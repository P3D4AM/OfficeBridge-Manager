# OfficeBridge Manager

<div dir="rtl">

**نسخه 0.1.0 — آزمایشی (v0.1.0-test.1)**

ابزار ویندوزی حرفه‌ای برای **نصب، مدیریت، عیب‌یابی، بازیابی و نگهداری ارتباط Reverse Tunnel بین شبکه داخلی دفتر و سرور اینترنتی (VPS)** — بدون نیاز به اجرای دستی دستورات Linux و PowerShell.

این نرم‌افزار فقط یک SSH Client نیست؛ یک محصول کامل برای استقرار امن معماری **VLESS Reverse خود Xray** است که بین VPS ایران و CRM دفتر تونل معکوس برقرار می‌کند:

```
Internet → VPS ایران (Xray Office Portal) → VLESS Reverse Tunnel/TLS → Windows OfficeBridge → CRM دفتر
```

| | |
|---|---|
| زبان و چارچوب | C# / .NET 10 / WPF (MVVM) |
| طراحی | WPF UI (Fluent) + فونت Vazirmatn + راست‌به‌چپ + دارک/لایت |
| ارتباط | SSH.NET (SSH + SFTP) با Host Key Pinning |
| سریال‌سازی | System.Text.Json |
| لاگ | Serilog |
| رمزهای محرمانه | Windows DPAPI (LocalMachine) |
| تست | xUnit — ۸۶ تست (کانفیگ، UUID، Rollback، Port Collision و…) |

---

## امکانات

- **داشبورد** — وضعیت لحظه‌ای ۷ جزء زنجیره (SSH، سرویس Portal، Bridge ویندوز، Task Scheduler، CRM، گواهی TLS، تست End-to-End) با زمان آخرین بررسی + دکمه‌های سلامت/راه‌اندازی/توقف/راه‌اندازی مجدد.
- **ویزارد راه‌اندازی اولیه ۱۸ مرحله‌ای** — از شناسایی ویندوز و xray.exe تا نصب کامل و تست End-to-End؛ تأیید اثر انگشت کلید میزبان و خلاصه نهایی تنظیمات از شما پرسیده می‌شود.
- **مدیریت سرویس‌ها** — Start/Stop/Restart/Enable/Disable مستقل برای Portal (systemd) و Bridge (پردازش ویندوز + Task Scheduler) با نمایش PID و آخرین لاگ‌ها.
- **تشخیص و عیب‌یابی ۱۷ آزمونه** — از اتصال SSH تا تست HTTP انتهای زنجیره؛ خطای تونل به‌صورت علت‌محور (TCP / TLS / UUID / Reverse Handshake / Routing / Firewall / CRM) دسته‌بندی و با راه‌حل نمایش داده می‌شود.
- **گزارش عملیات** — ثبت مرحله‌به‌مرحله هر عملیات با مدت، نتیجه و جزئیات؛ خروجی TXT و JSON.
- **نسخه‌های پشتیبان** — پشتیبان‌گیری خودکار پیش از هر تغییر، تاریخچه نسخه‌ها، بازیابی امن.
- **تنظیمات** — تغییر همه پارامترها؛ رمز SSH هرگز متن ساده ذخیره نمی‌شود (DPAPI).

## ایمنی عملیات روی VPS (خیلی مهم)

برنامه **مطلقاً** به منابع زیر دست نمی‌زند:

- `/usr/local/x-ui/bin/config.json` و `x-ui.service` (پنل فعلی)
- DFR، strongSwan، IPsec، تونل فعلی سرور

فقط موارد اختصاصی خودش را می‌نویسد:

- `/etc/xray-office/portal.json`
- `/etc/systemd/system/xray-office-portal.service`
- `/var/log/xray-office/`

هر تغییر فایل با این ترتیب انجام می‌شود: **بررسی مالکیت فایل ← تهیه Backup ← نوشتن فایل موقت ← اعتبارسنجی با `xray run -test` ← جایگزینی اتمیک ← Restart ← بررسی وضعیت**؛ در صورت شکست، وضعیت قبلی به‌صورت خودکار بازگردانی می‌شود. پورت اشغال‌شده توسط سرویس غیرمرتبط، عملیات را متوقف می‌کند. هیچ قانون Firewall/NAT تغییر نمی‌کند.

در سمت ویندوز، دسترسی شبکه Bridge با قوانین `firewall` در Freedom **فقط به TCP همان IP و پورت CRM** محدود است — این محدودیت هرگز حذف نمی‌شود و دسترسی عمومی به کل شبکه LAN ایجاد نمی‌شود.

## شروع سریع

1. ویندوز 10/11 x64؛ V2RayN (با Xray 26.11.9) نصب‌شده؛ دسترسی Administrator.
2. برنامه را نصب/اجرا کنید (نصب‌کننده Inno Setup یا خروجی مستقل win-x64).
3. در صفحه **تنظیمات** IP و پورت SSH و رمز VPS را وارد و ذخیره کنید.
4. به **راه‌اندازی اولیه** بروید و «شروع راه‌اندازی» را بزنید؛ مراحل را دنبال کنید.
5. پس از تست End-to-End (پاسخ 302 از CRM)، زنجیره برقرار است. پاسخ `302` با مقصد `Cartables/Cartables/HomePage` در وضعیت فعلی CRM **موفقیت** است، نه خطا.

مستندات کامل:

- [معماری](docs/ARCHITECTURE.md)
- [امنیت](docs/SECURITY.md)
- [راهنمای نصب](docs/INSTALL.md)
- [راهنمای استفاده](docs/USAGE.md)
- [راهنمای عیب‌یابی](docs/TROUBLESHOOTING.md)

## ساخت از سورس

```bash
# Windows / Linux / macOS (SDK دات‌نت 10):
dotnet build OfficeBridgeManager.sln
dotnet test OfficeBridgeManager.sln

# خروجی ویندوز x64 مستقل:
dotnet publish src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj \
  -c Release -r win-x64 --self-contained true -o publish/win-x64
```

نصب‌کننده: `installer/OfficeBridgeManager.iss` با Inno Setup 6+ (اسکریپت PowerShell کمکی: `scripts/build-installer.ps1`).

## ساختار پروژه

```
OfficeBridgeManager.sln
src/
  OfficeBridgeManager.App/             ← رابط WPF (MVVM، فارسی، RTL، Fluent)
  OfficeBridgeManager.Core/            ← مدل‌ها، قراردادها، تولید کانفیگ Xray، ارکستراتور ۱۸ مرحله‌ای
  OfficeBridgeManager.Infrastructure/  ← SSH/SFTP، Deploy امن با Rollback، systemd، Task Scheduler، DPAPI، گزارش
  OfficeBridgeManager.Tests/           ← ۸۶ تست xUnit
installer/  docs/  scripts/  .github/workflows/
```

## وضعیت زیرساخت مرجع

| پارامتر | مقدار |
|---|---|
| VPS | 85.9.106.5 (Debian) — Xray 26.11.9 از x-ui (فقط‌خواندنی) |
| گواهی TLS | `/root/cert/ip/fullchain.pem` و `privkey.pem` (Symlink پایدار) |
| پورت Portal / Tunnel | 2443 / 18080 |
| CRM | 192.168.1.220:800 |
| Bridge ویندوز | `C:\ProgramData\OfficeBridge\xray.exe` (کپی مستقل از V2RayN) |

## نقشه راه (نسخه‌های بعدی)

مدیریت چند VPS/دفتر/CRM، چند تونل مستقل، دامنه‌ها و Caddy، کنترل دسترسی، مانیتورینگ پیشرفته و اعلان قطع — معماری جاری (سرویس‌های تزریقی و مدل قابل توسعه) برای این افزوده‌ها آماده است.

---

ساخته‌شده برای P3D4AM — GNU/Linux امتحان نشده است؛ خروجی رسمی ویندوز x64 است.

</div>
