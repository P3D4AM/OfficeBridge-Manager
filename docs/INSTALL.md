<div dir="rtl">

# راهنمای نصب OfficeBridge Manager

## پیش‌نیازها

**ویندوز (دفتر):**
- Windows 10/11 x64 با دسترسی Administrator
- V2RayN نصب‌شده با Xray ≥ 26.x (مسیر معمول: `C:\Program Files\v2rayN Desktop\bin\xray\xray.exe`)
- دسترسی شبکه به VPS خودتان و به سرویس داخلی شبکه دفتر (مثال عمومی مستندات: `192.168.10.20:8080`)

**VPS:**
- Debian/Ubuntu با دسترسی root (SSH)
- پنل سنایی / X-UI نصب‌شده با Xray ≥ 26.x (مسیر معمول: `/usr/local/x-ui/bin/xray-linux-amd64`)
- حالت Portal اختصاصی: گواهی TLS شما در مسیرهای دلخواه (مثال عمومی: `/etc/ssl/officebridge/fullchain.pem` و `privkey.pem`)
- حالت یکپارچه‌سازی: **Caddy نصب‌شده** + دامنه‌ای که A-record آن به IP همین VPS اشاره می‌کند (مثال عمومی: `office.example.com`)
- ابزارهای استاندارد: systemd، openssl، curl، sqlite3 (برای یکپارچه‌سازی)

هیچ نصب Python/Git/ابزار توسعه‌ای روی سیستم مقصد لازم نیست.

> همه مقادیر این سند نمونه‌های عمومی مستندات هستند؛ در اولین اجرا مقادیر واقعی خودتان از شما پرسیده می‌شود و هیچ پیش‌فرض شخصی وجود ندارد.

## روش ۱ — نصب‌کننده (پیشنهادی)

1. `OfficeBridgeManager-Setup-<version>.exe` را اجرا کنید (کلیک راست → Run as administrator خودکار به‌خاطر UAC).
2. مسیر پیش‌فرض `C:\Program Files\OfficeBridge Manager` است.
3. پس از نصب، از منوی Start «OfficeBridge Manager» را اجرا کنید.

**نصب‌کننده چه می‌کند:**
- فایل‌های برنامه را کپی می‌کند (DataDir: `C:\ProgramData\OfficeBridge` جدا از Program Files است).
- **به داده‌های تنظیمات و Backupها دست نمی‌زند** — در Update حفظ می‌شوند.
- برنامه را اجرا می‌کند.

**Update:** نصب نسخه جدید روی نسخه قبلی مجاز است؛ تنظیمات v0.1.0 خودکار به شکل v0.2.0 مهاجرت می‌کند (نسخه اصلی در `settings.json.legacy-v0.1.bak` حفظ می‌شود).

**Uninstall:** Bridge و Task اختصاصی را متوقف/حذف می‌کند اما منابع VPS را دست نمی‌زند (حذف کامل سمت VPS از داخل برنامه: صفحه سرویس‌ها).

## روش ۲ — بسته مستقل (Self-contained)

1. `publish/win-x64` (یا ZIP آن) را دانلود و در پوشه‌ای مثل `C:\Tools\OfficeBridgeManager` باز کنید.
2. `OfficeBridgeManager.exe` را اجرا کنید (UAC برای Administrator می‌پرسد).
3. نیازی به نصب .NET Runtime ندارد.

## ساخت از سورس

```bash
dotnet restore OfficeBridgeManager.sln
dotnet build  OfficeBridgeManager.sln -c Release
dotnet test   OfficeBridgeManager.sln -c Release        # ۲۰۱ تست
dotnet publish src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
```

ساخت نصب‌کننده (روی ویندوز با Inno Setup 6+):

```powershell
powershell -File scripts\build-installer.ps1
```

CI: `.github/workflows/build.yml` روی windows-latest هر push/تگ: restore + build + test + publish + آرتیفکت ZIP + **اجرای واقعی EXE (Startup Smoke)**.

## اولین اجرا

1. صفحه **تنظیمات** → مشخصات خودتان: VPS (IP/پورت SSH/رمز یا کلید)، سرویس داخلی (IP/پورت)، و در حالت یکپارچه‌سازی **دامنه** (و در صورت تمایل Inbound؛ ویزارد حین اجرا هم می‌پرسد).
2. صفحه **ویزارد** → حالت اتصال را انتخاب کنید → «شروع راه‌اندازی».
3. حالت یکپارچه‌سازی: تشخیص پنل سنایی، فهرست Inboundها و **انتخاب Inbound کاربران فعلی** انجام می‌شود؛ سپس DNS/گواهی بررسی و Diff نمایش داده می‌شود.
4. تأییدها را با دقت بخوانید (خلاصه تغییرات + هشدار Restart سرویس x-ui) و تأیید کنید.
5. در داشبورد «بررسی سلامت کل سیستم» را اجرا کنید — همه کارت‌ها سبز یعنی زنجیره سالم است.
6. برای کاربران V2RayN: از صفحه تنظیمات، **قانون مسیریابی عمومی** را کپی/Export کنید.

</div>
