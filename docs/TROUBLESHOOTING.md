<div dir="rtl">

# راهنمای عیب‌یابی OfficeBridge Manager

همواره اول از صفحه **تشخیص و عیب‌یابی → اجرای همه آزمون‌ها** استفاده کنید؛ ردیف ناموفق علت و راه‌حل را نشان می‌دهد. جدول‌های زیر علائم شایع را کامل می‌کنند.

## جدول علائم

| علامت | علت احتمالی | راه‌حل |
|---|---|---|
| «کلید میزبان VPS تغییر کرده» | سرور بازنصب/جابه‌جا شده یا اتفاق امنیتی | اگر مطمئنید سرور معتبر است: تنظیمات → پاک‌کردن اثر انگشت → اتصال مجدد و تأیید جدید |
| «کاربر SSH باید root باشد» | ورود با کاربر غیر root | با root وصل شوید (برنامه از sudo استفاده نمی‌کند) |
| «پورت … در حال استفاده» | سرویس دیگری روی 2443/18080 | سرویس اشغال‌کننده را بررسی/جابه‌جا کنید؛ برنامه خودش مق干预 نمی‌کند |
| «گواهی TLS منقضی شده» | انقضای واقعی | تمدید گواهی؛ سپس دوباره ویزارد (مسیرهای Symlink پایدارند) |
| «IP سرور در SAN گواهی موجود نیست» | گواهی برای IP دیگر صادر شده | گواهی مناسب همان IP تهیه کنید |
| «کلید خصوصی با گواهی TLS تطابق ندارد» | جابه‌جایی Symlinkها پس از تمدید | مسیرهای تنظیمات را با مسیرهای واقعی تطبیق دهید و دوباره ویزارد اجرا کنید |
| «دسترسی به CRM … برقرار نشد» | فایروال ویندوز/شبکه یا CRM خاموش | connectivity دفتر را بررسی کنید؛ سپس آزمون «اتصال ویندوز به CRM» |
| Wizard در «اعتبارسنجی کانفیگ‌ها» رد می‌شود | نسخه Xray ناسازگار | دو سمت باید Xray ≥ 26.x باشند؛ نسخه‌ها را یکسان کنید |
| سرویس Portal بعد از restart فعال نمی‌شود | کانفیگ/گواهی/پورت | صفحه سرویس‌ها → لاگ journalctl را بخوانید؛ معمولاً علت در لاگ هست |
| تست End-to-End بدون پاسخ | تونل معکوس برقرار نشده | تشخیص → «اتصال Reverse Tunnel» علت دقیق (TCP/TLS/UUID/Handshake/Routing/Firewall/CRM) را می‌گوید |
| Bridge بلافاصله خاموش می‌شود | کانفیگ نامعتبر یا مشکل شبکه دفتر | صفحه سرویس‌ها → لاگ `error.log` در `C:\ProgramData\OfficeBridge\logs` |
| «xray.exe یافت نشد» | V2RayN حذف/جابه‌جا شده | نصب مجدد V2RayN یا اصلاح مسیر در تنظیمات |
| V2RayN خودش قطع/سنگین شده | مربوط به OfficeBridge نیست | برنامه هرگز پردازش xray که config آن `office-bridge.json` نیست را متوقف نمی‌کند |
| UAC/دسترسی رد می‌شود | اجرای بدون Administrator | برنامه را با Run as administrator اجرا کنید (نیاز ذاتی به Task Scheduler و ProgramData) |
| رمز SSH «همیشه غلط» | ذخیره نشدن رمز جدید | در تنظیمات رمز را دوباره وارد و ذخیره کنید؛ DPAPI به کاربر/ماشین وابسته است |
| برنامه موقع باز شدن با خطا بسته می‌شود | خطای راه‌اندازی (مثلاً NullReferenceException) | فایل لاگ روز را در `%LOCALAPPDATA%\OfficeBridgeManager\Logs` باز کنید؛ مرحله وقوع، نوع خطا، پیام و Stack Trace کامل ثبت شده است (همچنین `crash-*.log`) |
| برنامه بدون فایل تنظیمات اجرا نمی‌شود | settings.json ناقص/نول/خراب | از v0.1.1 فایل‌های ناقص، دارای `null` و خراب به‌صورت امن بازتولید می‌شوند (مقادیر سالم حفظ می‌شود)؛ اگر باز هم مشکل بود لاگ بفرستید |

## عیب‌یابی خطای راه‌اندازی (Startup Crash)

از نسخه 0.1.1 همه خطاهای Startup در فایل جداگانه ثبت می‌شوند — مستقل از مسیر نصب و قابل نوشتن توسط کاربر:

- `%LOCALAPPDATA%\OfficeBridgeManager\Logs\startup-<زمان>.log` — سرآیند محیط، مرحله‌به‌مرحله راه‌اندازی، خطاها با نوع/پیام/Stack Trace/خطاهای داخلی.
- `%LOCALAPPDATA%\OfficeBridgeManager\Logs\crash-<زمان>.log` — گزارش جداگانه خطاهای مرگبار (AppDomain / OnStartup).
- `%LOCALAPPDATA%\OfficeBridgeManager\Logs\app-<تاریخ>.log` — لاگ عمومی برنامه (Serilog).

پیام خطای رابط کاربری هم مسیر این پوشه را نشان می‌دهد. هیچ رمز یا مقدار محرمانه‌ای در این لاگ‌ها نوشته نمی‌شود.

## خروجی End-to-End مورد انتظار

```
HTTP/1.1 302 Found
Server: Microsoft-IIS/10.0
Location: /Cartables/Cartables/HomePage
```

**کد 302 = موفقیت** (رفتار عادی CRM هنگام بازگرداندن صفحه اصلی). کدهای دیگر HTTP هم به معنی سالم بودن زنجیره اند (پاسخ از CRM آمده).

## لاگ‌ها و فایل‌ها

| فایل | محتوا |
|---|---|
| `%LOCALAPPDATA%\OfficeBridgeManager\Logs\startup-*.log` | لاگ مرحله‌به‌مرحله راه‌اندازی + خطاها (از v0.1.1) |
| `%LOCALAPPDATA%\OfficeBridgeManager\Logs\crash-*.log` | گزارش خطاهای مرگبار (از v0.1.1) |
| `%LOCALAPPDATA%\OfficeBridgeManager\Logs\app-*.log` | لاگ عمومی برنامه (Serilog — از v0.1.1 واقعاً نوشته می‌شود) |
| `C:\ProgramData\OfficeBridge\logs\error.log` | خطای Xray ویندوز |
| `C:\ProgramData\OfficeBridge\reports\*.json` | گزارش عملیات‌ها (قابل خروجی TXT/JSON) |
| `C:\ProgramData\OfficeBridge\backups\` | نسخه‌های پشتیبان + `backups.json` |
| `C:\ProgramData\OfficeBridge\settings.json` | تنظیمات (بدون محرمانه) |
| `C:\ProgramData\OfficeBridge\secrets.dat` | رمزها (DPAPI — قابل خواندن با متن ساده نیست) |
| روی VPS: `/var/log/xray-office/` | لاگ Xray پورتال (از طریق صفحه سرویس‌ها هم قابل مشاهده) |

## بازگردانی دستی (وقتی UI در دسترس نیست)

هر تغییر برنامه Backup دارد؛ نسخه‌ها در `C:\ProgramData\OfficeBridge\backups\<id>\`:

- `portal.json` و `xray-office-portal.service` → کپی روی VPS در همان مسیرها (پس از `xray run -test`) و `systemctl restart xray-office-portal`.
- `office-bridge.json` → کپی به `C:\ProgramData\OfficeBridge\` و راه‌اندازی مجدد Bridge.

راهنمای کامل رفتار بازگردانی: مستند [معماری](ARCHITECTURE.md).

</div>
