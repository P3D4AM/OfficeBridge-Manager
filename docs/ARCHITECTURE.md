<div dir="rtl">

# معماری OfficeBridge Manager

## نمای کلی

```
┌─────────────────────────────── Windows (دفتر) ────────────────────────────────┐
│  OfficeBridge Manager (WPF, RTL, Fluent, MVVM)                                │
│  ├── App: صفحات + ViewModelها + DI (Microsoft.Extensions.DependencyInjection)  │
│  ├── Core: مدل‌ها، قراردادها، XrayConfigService، DeploymentOrchestrator        │
│  └── Infrastructure: SshService، VpsDeploymentService، WindowsBridge، DPAPI،…  │
│         │ SSH/SFTP (SSH.NET + Host Key Pinning)                                │
└─────────┼───────────────────────────────────────────────────────────────────────┘
          ▼
┌────────────── VPS ایران (Debian) ─────────────┐
│ x-ui + Xray 26.11.9  (نمی‌آید در دست‌کاری شود) │
│ /etc/xray-office/portal.json                  │
│ systemd: xray-office-portal.service            │
└───────────────┬───────────────────────────────┘
                │ VLESS Reverse + TLS (2443)
                ▼
      Windows Bridge (C:\ProgramData\OfficeBridge\xray.exe + office-bridge.json)
                │  freedom + firewall: فقط TCP → 192.168.1.220:800
                ▼
                CRM
```

## جریان ترافیک (VLESS Reverse جدید Xray 26.x)

1. Bridge (ویندوز) با Outbound VLESS Reverse به `85.9.106.5:2443` وصل می‌شود (TLS؛ serverName = IP سرور؛ allowInsecure=false).
2. در VPS، Inbound عمومی VLESS+TLS (2443) با کلاینتی که `reverse.tag = "reverse-out"` دارد، این اتصال معکوس را در اختیار مخرن مسیریابی قرار می‌دهد.
3. Inbound `tunnel` روی `127.0.0.1:18080` (فقط TCP) ترافیک ورودی را با قانون مسیریابی به `reverse-out` می‌فرستد.
4. ترافیک از تونل معکوس به Bridge می‌رسد (به‌صورت Inbound مجازی با tag `reverse-in`).
5. قانون مسیریابی Bridge، ترافیک را به Outbound `freedom` (tag `reverse-direct`) می‌فرستد که با `redirect` به `192.168.1.220:800` می‌رود و با `firewall` فقط همان IP:پورت TCP را مجاز می‌کند و **بقیه همه block** است.
6. Outbound پیش‌فرض Bridge نوع `blackhole` است؛ هیچ ترافیکی خارج از مسیر تعریف‌شده خارج نمی‌شود.

> ساختار کانفیگ بر اساس مستندات رسمی Xray (VLESS Reverse) و رفتار سورس Xray-core 26.x اعتبارسنجی شده است: فرمت جدید VLESS Outbound مسطح (بدون `vnext`)، Inbound با نام `tunnel` (نام ثبت‌شده برای dokodemo-door)، و `firewall` (نام فعلی قابلیتی که در نسخه‌های جدید `finalRules` نام داشت — همان «رفتار نهایی Rules در Freedom»).

## لایه‌ها

### Core (بدون وابستگی)

- **Models**: `AppSettings`، `DeploymentModels` (Context/Result/Stage)، `DiagnosticsModels`، `ServiceModels`، `BackupModels`، `ReportModels`.
- **Abstractions**: `ISshService` (با Host Key Pinning)، `IXrayConfigService`، `IVpsDeploymentService`، `IBridgeDeploymentService`، `IDiagnosticsService`، `IBackupService`، `IReportService`، `ISettingsService`، `ISecretStore`، `IPathProvider`، `ITaskSchedulerService`، `ITcpProbe`، `IDeploymentInteraction`.
- **Logic**:
  - `XrayConfigService` — تولید `portal.json`، `office-bridge.json`، unit systemd و XML تسک زمان‌بند؛ تشخیص «فایل متعلق به ما» (`LooksLikeManagedConfig/Unit`).
  - `SafeCommand` — تنها مرجع ساخت فرمان‌های راه دور؛ همه ورودی‌ها با نقل‌قول یونیکسی ایمن می‌شوند.
  - `PathPolicy` — فهرست مجاز مسیرهای خواندن/نوشتن روی VPS؛ محافظ صریح از x-ui/IPsec/strongSwan/DFR.
  - `Validators` — اعتبارسنجی فارسی همه تنظیمات.
  - `DeploymentOrchestrator` — خط‌لوله ۱۸ مرحله‌ای با پیشرفت، گزارش و بازگردانی.

### Infrastructure

- `SshService` — SSH.NET + SFTP؛ اثر انگشت SHA256 کلید میزبان؛ ناشناخته = پرسش از کاربر، تغییر‌یافته = قطع اتصال.
- `VpsDeploymentService` — استقرار امن (stage → validate → atomic mv → enable/restart → تأیید) + Rollback مالکیت‌محور.
- `WindowsBridgeController` — شناسایی/کپی xray.exe از V2RayN، اعتبارسنجی محلی، مدیریت پردازش (فقط پردازش‌هایی که CommandLine شامل `office-bridge.json` است)، Task Scheduler.
- `TaskSchedulerService` — ثبت XML تسک (BootTrigger، SYSTEM، RestartOnFailure) با schtasks.
- `DiagnosticsService` — ۱۷ آزمون با علت و راه‌حل؛ دسته‌بندی علت شکست تونل.
- `BackupService` / `ReportService` / `SettingsService` / `DpapiSecretStore` / `PathProvider` / `TcpProbe`.
- `DependencyInjection` — ثبت همه سرویس‌ها.

### App (WPF)

- `MainWindow` (FluentWindow و WPF-UI) + سایدبار راست‌چین + ناوبری Frame.
- صفحات: Dashboard، Wizard (۱۸ مرحله)، Services، Diagnostics، Reports، Backups، Settings.
- `UiDeploymentInteraction` — تأییدیه‌های ویزارد (اثر انگشت / خلاصه نهایی) با TaskCompletionSource؛ رشته UI هرگز بلاک نمی‌شود.
- تم دارک/لایت با دو دیکشنری رنگ + `ApplicationThemeManager`.

## خط‌لوله استقرار (۱۸ مرحله)

```
شناسایی ویندوز → شناسایی xray.exe (V2RayN) → نسخه/SHA256 → اعتبارسنجی تنظیمات
→ اتصال SSH → تأیید اثر انگشت → پیش‌نیازهای VPS (Debian/root/systemd/openssl/Xray)
→ آزادی پورت‌ها (2443/18080) → بازرسی گواهی TLS (خوانایی/انقضا/SAN/تطابق کلید)
→ دسترسی ویندوز به CRM → UUID (تولید/بازیابی) → تولید کانفیگ دو سمت → خلاصه و تأیید شما
→ اعتبارسنجی کانفیگ‌ها (xray run -test هر دو سمت) → Backup → نصب Portal
→ نصب Bridge (کپی باینری + Task Scheduler + اجرا) → تست End-to-End
```

قواعد بازگردانی:

- شکست قبل از نصب Portal → هیچ نوشتاری انجام نشده است.
- شکست در نصب Portal → خود سرویس نصب، وضعیت قبلی را بازمی‌گرداند.
- شکست در نصب Bridge → ارکستراتور Portal را به وضعیت پیش از استقرار بازمی‌گرداند.
- شکست تست End-to-End → استقرار باقی می‌ماند (کانفیگ‌ها معتبرند؛ علت را صفحه تشخیص مشخص می‌کند) و نتیجه «ناموفق» ثبت می‌شود.

## تست‌ها (۸۶ مورد)

- ساختار JSON دو سمت (VLESS مسطح، `tunnel`، گواهی از Symlink، `firewall` فقط CRM، blackhole پیش‌فرض) و **تطابق UUID دو سمت**.
- ایمنی فرمان‌ها (Quote دقیق علیه حملات الحاق رشته).
- `PathPolicy` (ردنویتن x-ui/IPsec/strongSwan/DFR، مجاز بودن مسیرهای خود ما).
- استقرار واقعی `VpsDeploymentService` روی SSH فیک: موفقیت، رد کانفیگ، عدم فعال‌سازی سرویس، **رفتن‌به‌عقب‌ کامل**، عدم دست‌کاری فایل غیر.
- ارکستراتور: مسیر سعادت، شکست‌های مرحله‌ای مختلف، Summary رد‌شده، شکست SSH، بازنوی (Update) idempotent.
- تنظیمات/گزارش/پشتیبان round-trip و خروجی‌ها.

</div>
