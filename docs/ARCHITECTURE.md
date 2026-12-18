<div dir="rtl">

# معماری OfficeBridge Manager

## نمای کلی

```
┌─────────────────────────────── Windows (دفتر) ────────────────────────────────┐
│  OfficeBridge Manager (WPF, RTL, Fluent, MVVM)                                │
│  ├── App: صفحات + ViewModelها + DI (Microsoft.Extensions.DependencyInjection)   │
│  ├── Core: مدل‌ها، قراردادها، منطق ادغام سنایی/Caddy/فایروال، ارکستراتورها      │
│  └── Infrastructure: SSH، استقرار، پنل سنایی، Caddy، فایروال، DPAPI،…           │
│         │ SSH/SFTP (SSH.NET + Host Key Pinning)                                │
└─────────┼───────────────────────────────────────────────────────────────────────┘
          ▼
┌────────────── VPS کاربر (Debian) ──────────────┐
│ x-ui + Xray 26.11.9 (فقط‌خواندنی/تراکنشی)        │
│ Caddy (443 عمومی مسدود، 8443 داخلی Loopback)     │
│ /etc/xray-office/portal.json (Portal تونل معکوس) │
│ systemd: xray-office-portal.service              │
└───────────────┬────────────────────────────────┘
                │ VLESS Reverse + TLS (پورت عمومی کاربر)
                ▼
      Windows Bridge (C:\ProgramData\OfficeBridge\xray.exe + office-bridge.json)
                │  freedom + finalRules: فقط TCP → سرویس داخلی
                ▼
                سرویس داخلی (مثال عمومی: 192.168.10.20:8080)
```

## دو حالت اتصال

### حالت ۱ — Portal اختصاصی (v0.1.0، کامل حفظ شده)

1. Bridge با Outbound VLESS Reverse به VPS وصل می‌شود (TLS؛ serverName = آدرس سرور؛ allowInsecure=false).
2. Inbound عمومی VLESS+TLS با کلاینتی که `reverse.tag = "reverse-out"` دارد، اتصال معکوس را ثبت می‌کند.
3. Inbound `tunnel` روی `127.0.0.1:18080` (فقط TCP) ترافیک را با قانون مسیریابی به `reverse-out` می‌فرستد.
4. در Bridge، قانون مسیریابی به Outbound `freedom` (tag `reverse-direct`) با `redirect` به سرویس داخلی و **`finalRules` فقط همان IP:پورت TCP** مجاز و بقیه block.
5. Outbound پیش‌فرض Bridge `blackhole` است.

### حالت ۲ — یکپارچه‌سازی با Inbound موجود سنایی (v0.2.0)

```
کاربران مجاز V2RayN → Inbound فعلی سنایی (بدون Credential جدید)
   → Rule دامنه (full:office.example.com)
   → Outbound office-crm (freedom، redirect به 127.0.0.1:8443، finalRules فقط همان مقصد)
   → Caddy داخلی HTTPS :8443 (bind 127.0.0.1) → reverse_proxy 127.0.0.1:18080
   → Portal تونل معکوس → Windows Bridge → سرویس داخلی
```

جزئیات کامل تشخیص/ادغام/تراکنش/بازگردانی: [SANAEI-INTEGRATION.md](SANAEI-INTEGRATION.md). جزئیات Caddy/ACME/فایروال: [FIREWALL-AND-CADDY.md](FIREWALL-AND-CADDY.md).

> ساختار کانفیگ بر اساس مستندات رسمی Xray اعتبارسنجی شده: فرمت VLESS Outbound مسطح، Inbound با نام `tunnel`، و `finalRules` (قابلیت واقعی Freedom در Xray ≥ 26.5.3 — کلید `firewall` که v0.1.0 استفاده می‌کرد هرگز در Xray-core وجود نداشت و در v0.2.0 اصلاح شد).

## لایه‌ها

### Core (بدون وابستگی)

- **Models**: `AppSettings` (+ `IntegrationSettings`)، `DeploymentModels`، `IntegrationStageModels`، `SanaeiModels`، `DiagnosticsModels`، `ServiceModels`، `BackupModels`، `ReportModels`.
- **Abstractions**: `ISshService`، `IXrayConfigService`، `IVpsDeploymentService`، `IBridgeDeploymentService`، `IDiagnosticsService`، `IBackupService`، `IReportService`، `ISettingsService`، `ISecretStore`، `IPathProvider`، `ITaskSchedulerService`، `ITcpProbe`، `IDeploymentInteraction` (+ تأیید Restart و انتخاب Inbound)، `ISanaeiService`، `ICaddyService`، `IFirewallService`، `IDnsResolver`، `IDomainCheckService`.
- **Logic**:
  - `XrayConfigService` — تولید کانفیگ‌های دو سمت + اثر انگشت چندسیگنالی مالکیت فایل‌ها.
  - `SanaeiMerge` — ادغام خالص Outbound/Rule در قالب X-UI (Idempotent، جای‌گذاری صحیح، تشخیص تعارض).
  - `CaddyfileMerge` — ادغام بلوک مدیریت‌شده در Caddyfile.
  - `FirewallPlan` — قاعده اختصاصی 443 و طبقه‌بندی Backend.
  - `SettingsMigrator` — مهاجرت v0.1.0→v0.2.0 (crmHost→targetHost).
  - `V2RayNRuleExport` — قانون مسیریابی سمت کاربر.
  - `SafeCommand` — تنها مرجع فرمان‌های راه دور با نقل‌قول یونیکس.
  - `PathPolicy` — فهرست مجاز مسیرها؛ محافظ صریح از x-ui/IPsec/strongSwan/DFR.
  - `Validators` (حالت‌آگاه)، `DeploymentOrchestrator` (۱۸ مرحله)، `IntegrationOrchestrator` (۲۰ مرحله).

### Infrastructure

- `SshService` — SSH.NET + SFTP؛ اثر انگشت SHA256؛ ناشناخته = پرسش، تغییر‌یافته = قطع.
- `VpsDeploymentService` — استقرار امن Portal + Rollback مالکیت‌محور (بررسی مالکیت **قبل** از توقف سرویس).
- `SanaeiService` — تشخیص فقط‌خواندنی، پشتیبان SQLite Backup API، به‌روزرسانی تراکنشی، Restart با تأیید، بازگردانی.
- `CaddyService` — تشخیص/Backup/اعتبارسنجی/Reload/بازگردانی Caddyfile + بازرسی گواهی داخلی.
- `FirewallService` — تشخیص Backend، قاعده Idempotent در IPv4/IPv6، Persistency با تأیید، Dry Run.
- `WindowsBridgeController` — کپی xray.exe، اعتبارسنجی با **Timeout واقعی پردازش** (Kill درخت پردازش)، Task Scheduler (نتیجه ثبت بررسی می‌شود)، مدیریت پردازش فقط با CommandLine شامل `office-bridge.json`.
- `TaskSchedulerService`، `DiagnosticsService`، `BackupService`، `ReportService`، `SettingsService` (+ مهاجرت)، `DpapiSecretStore`، `PathProvider`، `TcpProbe`، `DomainCheckService`.
- `DependencyInjection` — ثبت همه سرویس‌ها.

### App (WPF)

- صفحات: Dashboard (۱۳ کارت وضعیت)، Wizard دو مسیره، Services، Diagnostics، Reports، Backups، Settings (+ Export قانون V2RayN).
- `UiDeploymentInteraction` — تأییدیه‌های ویزارد (اثر انگشت / خلاصه / **انتخاب Inbound**) با TaskCompletionSource؛ رشته UI هرگز بلاک نمی‌شود؛ Restart سرویس‌های زنده با هشدار Modal.
- تم دارک/لایت + فونت Vazirmatn + RTL.

## تشخیص خطای راه‌اندازی (Startup Diagnostics)

- **قانون ترتیب**: مدیریت‌کننده‌های خطا (AppDomain/Dispatcher/TaskScheduler) **اولین کار** در `App.OnStartup` هستند.
- `StartupLog` در `%LOCALAPPDATA%\OfficeBridgeManager\Logs` هر مرحله (Culture، Serilog، DI، تنظیمات، تم، MainWindow، ناوبری) با BEGIN/END و خطاها با نوع/پیام/Stack/InnerException ثبت می‌کند؛ خرابی مرگبار در `crash-*.log` جداگانه.
- مدل تنظیمات در برابر فایل قدیمی/ناقص/نول/خراب مقاوم است؛ مقادیر سالم کاربر حفظ می‌شوند.
- **نکته XAML**: آیتم‌های ناوبری نباید `IsSelected="True"` بگیرند (علت ریشه‌ای NRE راه‌اندازی v0.1.0).

## خط‌لوله استقرار Portal اختصاصی (۱۸ مرحله)

```
شناسایی ویندوز → شناسایی xray.exe (V2RayN) → نسخه/SHA256 → اعتبارسنجی تنظیمات
→ اتصال SSH → تأیید اثر انگشت → پیش‌نیازهای VPS → آزادی پورت‌ها → بازرسی گواهی TLS
→ دسترسی ویندوز به سرویس داخلی → UUID (تولید/بازیابی) → تولید کانفیگ دو سمت
→ خلاصه و تأیید شما → اعتبارسنجی کانفیگ‌ها (xray run -test) → Backup
→ نصب Portal → نصب Bridge → تست End-to-End
```

## خط‌لوله یکپارچه‌سازی سنایی (۲۰ مرحله)

```
شناسایی ویندوز → شناسایی Xray مستقل → اعتبارسنجی تنظیمات → اتصال SSH + Host Key
→ شناسایی سیستم‌عامل VPS → تشخیص سنایی/X-UI و نسخه‌ها → بررسی Inboundها
→ انتخاب/تأیید Inbound کاربران → آزادی پورت‌های Portal → بازرسی گواهی Portal
→ دسترسی ویندوز به سرویس داخلی → بررسی DNS → تأیید اشاره دامنه به VPS
→ پیش‌نمایش X-UI (Merge + xray run -test) → پیش‌نمایش Caddy و فایروال (Dry Run)
→ Diff و خلاصه عملیات → تأیید صریح کاربر (+ تأیید Restart x-ui)
→ پشتیبان‌گیری و اعمال تغییرات → نصب Bridge → آزمون End-to-End
```

قواعد بازگردانی (هر دو مسیر):

- شکست قبل از نوشتن → هیچ نوشتاری انجام نشده است.
- شکست در اعمال هر جزء → همان جزء وضعیت قبلی را بازمی‌گرداند (قالب X-UI، Caddyfile، قاعده فایروال، Portal).
- شکست Bridge پس از اعمال → ارکستراتور Portal را بازمی‌گرداند و قالب X-UI از پشتیبان بازیابی می‌شود.
- شکست تست End-to-End → استقرار باقی می‌ماند و نتیجه «ناموفق» با علت دسته‌بندی‌شده ثبت می‌شود.
- هیچ بخش پشتیبان‌نشده به‌صورت خاموش رد نمی‌شود — نسخه پنل ناشناخته/گواهی غیرقابل استفاده/Backend مبهم ⇒ توقف با پیام روشن.

## تست‌ها (۲۰۱ مورد)

- ساختار JSON دو سمت (VLESS مسطح، `tunnel`، **finalRules فقط سرویس داخلی**، blackhole پیش‌فرض، تطابق UUID).
- **ادغام سنایی**: فیکسچر عمومی کامل (چند Inbound/Outbound/Rule/کاربر) — حفظ بایت‌به‌بایت همه چیز جز افزودنی‌ها؛ Idempotency؛ تعارض تگ/دامنه؛ جای‌گذاری Rule؛ بازگردانی DB؛ رد نسخه ناشناخته؛ رد اعمال بدون تأیید Restart.
- **Caddy**: ادغام بلوک، حفظ Siteهای دیگر، اعتبارسنجی، Reload، بازگردانی.
- **فایروال**: قاعده 443 دو خانواده، Idempotency، حفظ قوانین موجود، رد UFW/بدون Persistency، بازگردانی.
- **مهاجرت تنظیمات** v0.1→v0.2 + پشتیبان `.legacy-v0.1.bak` + Idempotency + **آزمون «پیش‌فرض‌های عمومی»** (نبود هر مقدار شخصی).
- اصلاحات ممیزی: نتیجه ثبت Task (شکست ⇒ نصب ناموفق + بازگردانی)، ترتیب مالکیت قبل از توقف، اثر انگشت چندسیگنالی، **Timeout واقعی پردازش با Kill درخت** (تست با پردازش واقعی آویزان).
- ارکستراتورهای دو مسیر: سعادت/شکست‌های مرحله‌ای/رد خلاصه/شکست SSH/بازنوی Idempotent.
- ایمنی فرمان‌ها، PathPolicy، تنظیمات/گزارش/پشتیبان، مقاومت راه‌اندازی، StartupLog.
- CI: Build + تست + publish + **اجرای واقعی EXE روی windows-latest** (Startup Smoke) و جمع‌آوری شواهد خرابی.

</div>
