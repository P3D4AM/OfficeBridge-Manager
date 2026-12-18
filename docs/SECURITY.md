<div dir="rtl">

# سند امنیت OfficeBridge Manager

## مدل تهدید و کنترل‌ها

| تهدید | کنترل |
|---|---|
| سرقت رمز SSH از دیسک | رمز فقط با **DPAPI (LocalMachine)** در `secrets.dat` ذخیره می‌شود؛ در `settings.json` هیچ محرمانه‌ای نیست. |
| سرقت رمز از لاگ‌ها | Serilog هرگز مقدار رمز/پس‌عبارت را لاگ نمی‌کند؛ فرمان‌های ثبت‌شده، مسیرها را quote می‌کنند نه محرمانه‌ها را. لاگ تشخیص راه‌اندازی (`StartupLog`) نیز **هرگز** محتوای تنظیمات/مقادیر محرمانه را نمی‌نویسد — فقط نوع خطا، پیام، Stack Trace، مرحله و مسیرها؛ تست اختصاصی هم عدم نشت UUID/JSON تنظیمات را کنترل می‌کند. |
| حمله MITM روی SSH | **Host Key Pinning**: اثر انگشت SHA256 با مقدار تأییدشده مقایسه می‌شود؛ کلید ناشناخته باید توسط شما صریحاً تأیید شود (AutoAccept ممنوع)؛ تغییر کلید → قطع اتصال. |
| تزریق دستور (Command Injection) | همه فرمان‌های راه دور از `SafeCommand` با quote یونیکسی ساخته می‌شوند؛ ورودی‌ها قبل‌تر با `Validators` sanitize می‌شوند (بدون `..`، newline، کاراکترهای غیرمجاز). |
| دست‌کاری منابع دیگر سرور | `PathPolicy` فقط مسیرهای اختصاصی OfficeBridge را مجاز می‌کند؛ x-ui/IPsec/strongSwan/DFR همیشه رد می‌شوند؛ حذف فایل فقط وقتی «فایل متعلق به ما» باشد. |
| پاک‌زدن تصادفی پیکربندی | قبل از هر جایگزینی: Backup + فایل موقت + `xray run -test` + جایگزینی اتمیک (`mv`)؛ در شکست، بازگردانی خودکار. |
| دسترسی گسترده شبکه از Bridge | `finalRules` در Freedom: فقط `allow tcp <IP:پورت سرویس داخلی>` سپس `block` همه (Xray ≥ 26.5.3 — کلید `firewall` v0.1.0 در v0.2.0 به مکانیزم واقعی اصلاح شد)؛ Outbound پیش‌فرض blackhole. **هیچ دسترسی عمومی به LAN ایجاد نمی‌شود.** |
| تغییر ناخواسته پنل سنایی | تشخیص فقط‌خواندنی؛ تنها تغییر = رکورد `xrayTemplateConfig` در تراکنش با پشتیبان SQLite Backup API؛ `config.json` تولیدی پنل و `x-ui.service` هرگز مستقیم نوشته نمی‌شوند؛ Restart فقط با تأیید صریح شما. |
| قطع کاربران هنگام Restart پنل | پیش از هر بازراه‌اندازی x-ui هشدار جداگانه با تأیید Yes/No نمایش داده می‌شود؛ در صورت شکست، مقدار قبلی بازگردانی می‌شود. |
| تغییر Caddyfile کاربر | فقط بلوک بین نشانگرهای BEGIN/END مال محصول تغییر می‌کند؛ Siteهای دیگر بایت‌به‌بایت حفظ می‌شوند؛ `caddy validate` قبل از reload. |
| گره‌زدن قوانین فایروال | فقط یک قاعده اختصاصی Commentدار (443، IPv4+IPv6) اضافه/ذخیره می‌شود؛ Flush/تغییر Policy ممنوع؛ Backend مبهم/UFW/firewalld/nft ⇒ توقف. |
| نشت دامنه/IP در نسخه عمومی | هیچ مقدار شخصی در کد/مستندات/تست/نصب‌کننده نیست (چک‌لیست: `docs/RELEASE_PRIVACY_CHECKLIST.md`)؛ پیش‌فرض‌ها خالی و ورودی ویزارد. |
| اجرای Bridge با کاربر معمولی/وابسته به V2RayN | کپی مستقل باینری در `C:\ProgramData\OfficeBridge` + Task Scheduler تحت SYSTEM؛ V2RayN هرگز تغییر نمی‌کند و پردازش‌های xray آن هرگز kill نمی‌شوند (فیلتر CommandLine روی `office-bridge.json`). |
| اجرای برنامه بدون دسترسی کافی | manifest با `requireAdministrator`؛ ویزارد در مرحله ۱ بررسی می‌کند. |
| Shell عمومی راه دور | برنامه هیچ Remote Shell بی‌قیدی ارائه نمی‌دهد؛ فقط فرمان‌های از‌پیش‌ساخته. |

## محرمانه‌ها

- کلیدهای محرمانه: `ssh-password` و `ssh-key-passphrase` — DPAPI LocalMachine + Entropy ثات-product.
- کلید خصوصی SSH و کلید خصوصی TLS **هرگز** از سرور خارج نمی‌شوند؛ مقایسه کلید/گواهی روی خود VPS با openssl انجام می‌شود.
- گواهی عمومی برای بازرسی SAN/انقضا دانلود می‌شود (بدون حساسیت).

## نقاط کلیدی برای ممیز

- `Core/Logic/SafeCommand.cs` — مبدل تنها-source برای فرمان‌ها.
- `Core/Logic/PathPolicy.cs` — فهرست مجاز مسیرها و کلیدواژه‌های محافظت‌شده.
- `Infrastructure/Ssh/SshService.cs` — منطق تأیید کلید میزبان.
- `Infrastructure/Remote/VpsDeploymentService.cs` — ترتیب stage/validate/swap/rollback و «فقط فایل خود ما».
- `Infrastructure/Windows/WindowsBridgeController.cs` — فیلتر پردازش برای Stop.
- `src/…/App/app.manifest` — سطح اجرا.

## محدودیت‌های شناخته‌شده (0.2.0)

1. **SSH Agent**: SSH.NET پشتیبانی پایدار از ssh-agent ندارد؛ دو حالت Password و PrivateKey (با passphrase) پشتیبانی می‌شود.
2. رمز در حافظه به‌صورت string نگه داشته می‌شود (محدودیت .NET/SSH.NET)؛ در لاگ‌ها هرگز ظاهر نمی‌شود و در فایل‌ها DPAPI‌ای است.
3. برنامه نیاز به Administrator دارد (طبیعت کار: Task Scheduler با SYSTEM و ProgramData).

## توصیه‌های عملیاتی

- بعد از هر تمدید گواهی، دوباره Wizard را اجرا کنید (مسیرهای Symlink پایدارند؛ محتوا به‌روز می‌شود).
- همیشه چند Backup اخیر نگه دارید (به‌طور پیش‌فرض ۲۰ نسخه).
- در تغییر IP سرور، علاوه بر تنظیمات، اثر انگشت قدیمی را از صفحه تنظیمات پاک کنید و دوباره تأیید کنید.
- توکن GitHub خود را اگر زمانی در محیطی لو رفته، Revoke کنید.

</div>
