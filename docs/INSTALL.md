<div dir="rtl">

# راهنمای نصب OfficeBridge Manager

## پیش‌نیازها

**ویندوز (دفتر):**
- Windows 10/11 x64 با دسترسی Administrator
- V2RayN نصب‌شده با Xray ≥ 26.x (مسیر پیش‌فرض: `C:\Program Files\v2rayN Desktop\bin\xray\xray.exe`)
- دسترسی شبکه به VPS (85.9.106.5:2443) و CRM (192.168.1.220:800)

**VPS (ایران):**
- Debian/Ubuntu با دسترسی root (SSH)
- Xray 26.x در `/usr/local/x-ui/bin/xray-linux-amd64` (نصب x-ui)
- گواهی TLS در `/root/cert/ip/fullchain.pem` و `/root/cert/ip/privkey.pem`
- ابزارهای استاندارد: systemd، openssl، curl

هیچ نصب Python/Git/ابزار توسعه‌ای روی سیستم مقصد لازم نیست.

## روش ۱ — نصب‌کننده (پیشنهادی)

1. `OfficeBridgeManager-Setup-<version>.exe` را اجرا کنید (کلیک راست → Run as administrator خودکار بهخاطر UAC).
2. مسیر پیش‌فرض `C:\Program Files\OfficeBridge Manager` است.
3. پس از نصب، از منوی Start «OfficeBridge Manager» را اجرا کنید.

**نصب‌کننده چه می‌کند:**
- فایل‌های برنامه را کپی می‌کند (DataDir: `C:\ProgramData\OfficeBridge` جدا از Program Files است).
- **به داده‌های تنظیمات و Backupها دست نمی‌زند** — در Update حفظ می‌شوند.
- برنامه را اجرا می‌کند.

**Update:** نصب نسخه جدید روی نسخه قبلی مجاز است؛ نصب‌کننده Bridge را قبل از کپی فایل‌ها به‌شکل امن متوقف می‌کند و پس از نصب، وضعیت سرویس/Task بازبینی می‌شود (`scripts\build-installer.ps1` فایل ساخت است).

**Uninstall:** Bridge و Task اختصاصی را متوقف/حذف می‌کند اما `/etc/xray-office` روی VPS را دست نمی‌زند (حذف کامل سمت VPS از داخل برنامه: صفحه سرویس‌ها → راهنمای حذف).

## روش ۲ — بسته مستقل (Self-contained)

1. `publish/win-x64` (یا ZIP آن) را دانلود و در پوشه‌ای مثل `C:\Tools\OfficeBridgeManager` باز کنید.
2. `OfficeBridgeManager.exe` را اجرا کنید (UAC برای Administrator می‌پرسد).
3. نیازی به نصب .NET Runtime ندارد.

## ساخت از سورس

```bash
dotnet build OfficeBridgeManager.sln          # Windows یا لینوکس (build عرضی WPF فعال است)
dotnet test OfficeBridgeManager.sln            # ۸۶ تست
dotnet publish src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
```

ساخت نصب‌کننده (روی ویندوز با Inno Setup 6+):

```powershell
powershell -File scripts\build-installer.ps1
```

CI: `.github/workflows/build.yml` روی windows-latest هر push/تگ: build + test + publish + آرتیفکت ZIP.

## اولین اجرا

1. صفحه **تنظیمات** → اطلاعات VPS و رمز SSH را پر و ذخیره کنید (رمز با DPAPI نگه داشته می‌شود).
2. صفحه **راه‌اندازی اولیه** → «شروع راه‌اندازی»؛ اثر انگشت کلید میزبان را در صورت ناشناخته بودن، با دقت تأیید کنید.
3. خلاصه نهایی را بازبینی و تأیید کنید؛ مراحل تا تست End-to-End خودکار پیش می‌روند.
4. در داشبورد «بررسی سلامت کل سیستم» را اجرا کنید — همه نقطه‌ها سبز یعنی زنجیره سالم است.

</div>
