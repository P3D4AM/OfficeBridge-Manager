# Caddy، دامنه/TLS و فایروال (v0.2.0)

مدیریت امن Caddy (HTTPS داخلی روی Loopback)، گواهی ACME و مسدودسازی 443 عمومی در IPv4/IPv6 — با حفظ کامل تنظیمات موجود کاربر.

> همه مثال‌ها عمومی هستند: دامنه `office.example.com`، VPS `203.0.113.10`.

## Caddy

### دو Listener منطقی (تولیدشده از تنظیمات واقعی کاربر)

```
# BEGIN OfficeBridge Manager (managed) — do not edit
office.example.com {
	reverse_proxy 127.0.0.1:18080
}

https://office.example.com:8443 {
	bind 127.0.0.1
	reverse_proxy 127.0.0.1:18080
}
# END OfficeBridge Manager (managed)
```

- Listener عمومی روی 443 باقی می‌ماند اما با فایروال از اینترنت مسدود است.
- Listener داخلی: `bind 127.0.0.1` روی پورت 8443 (قابل تنظیم) — همان مقصد Outbound `office-crm` سمت Xray.

### قواعد مدیریت Caddyfile

| قاعده | توضیح |
| --- | --- |
| تشخیص نسخه | `caddy version` |
| تشخیص Caddyfile | از `systemctl cat caddy` (مسیر `--config` در ExecStart) — نه فرض از مسیر استاندارد |
| Backup | کپی Caddyfile فعلی به `/var/backups/officebridge/` پیش از هر تغییر |
| محدوده تغییر | **فقط** بلوک بین نشانگرهای BEGIN/END مال ما؛ Siteهای دیگر بایت‌به‌بایت حفظ می‌شوند |
| Idempotent | اجرای مجدد بدون تغییر (مقایسه محتوای بلوک) و بدون ایجاد بلوک تکراری |
| ساختار مبهم | BEGIN بدون END ⇒ عملیات متوقف می‌شود |
| اعتبارسنجی | `caddy validate --config <staged> --adapter caddyfile` **قبل** از جایگزینی |
| جایگزینی | فایل stage شده با `mv` اتمیک جایگزین می‌شود |
| Reload | فقط پس از اعتبارسنجی موفق: `caddy reload` (fallback: `systemctl reload caddy`) |
| شکست | Caddyfile قبلی از پشتیبان بازگردانی و مجدداً reload می‌شود؛ شکستِ بازگردانی صادقانه گزارش می‌شود |

## گواهی و ACME

- **صدور/تمدید خودکار** توسط Caddy برای دامنه کاربر.
- **HTTP-01 روی پورت 80**: پورت 80 همیشه باز می‌ماند و پیش‌نیاز تمدید گواهی است؛ سلامت آن در Dashboard بررسی می‌شود.
- **TLS-ALPN-01 روی 443**: چون 443 با فایروال مسدود است، این مسیر Challenge شکست می‌خورد و Caddy خودکار به HTTP-01 برمی‌گردد — رفتار پیش‌فرض Caddy است؛ غیرفعال‌سازی ALPN لازم نیست (مطابق مستندات Caddy، Fallback خودکار است).
- **بررسی DNS**: رکوردهای A/AAAA دامنه از ویندوز حل و با IP VPS مقایسه می‌شوند؛ عدم تطابق مرحله ۱۳ ویزارد را متوقف می‌کند.
- **بررسی گواهی داخلی**: از خود VPS با `openssl s_client -connect 127.0.0.1:8443 -servername <domain>` — تاریخ انقضا و وضعیت تمدید در Dashboard نمایش داده می‌شود.

## فایروال

هدف دقیقاً یکی است: **TCP/443 از اینترنت در IPv4 و IPv6 مسدود شود** — پورت 80 (ACME) و همه پورت‌های دیگر (SSH، VLESS، Portal، IPsec، DFR) دست‌نخورده می‌مانند.

### قاعده اختصاصی محصول

```
-p tcp --dport 443 ! -d 127.0.0.1 -m comment --comment officebridge-manager-block-443 -j DROP
```

(در IPv6 مشابه با `! -d ::1`.) استثنای Loopback فقط برای مصرف‌کننده‌های محلی است؛ اینترنت به هیچ وجه به 443 نمی‌رسد.

### فرآیند ایمن

1. **تشخیص Backend**: iptables / ip6tables / netfilter-persistent / nftables / UFW / firewalld.
   - تنها حالت قابل تغییر در v0.2.0: `iptables + ip6tables + netfilter-persistent`.
   - UFW یا firewalld فعال، یا قواعد nftables موجود، یا وضعیت مبهم ⇒ عملیات **متوقف و گزارش** می‌شود.
   - بدون ابزار Persistency ⇒ توقف (تغییر پس از ری‌بوت ماندگار نمی‌شد).
2. **Backup**: خروجی `iptables-save` و `ip6tables-save` (وضعیت زنده و معتبر) در پوشه پشتیبان محصول.
3. **Idempotency**: با `iptables -C INPUT <spec>` وجود قاعده بررسی می‌شود؛ فقط در صورت نبود با `iptables -I INPUT 1 <spec>` اضافه می‌شود.
4. **مقایسه**: قوانین زنده دوباره خوانده و با قبل مقایسه می‌شوند (فقط افزودنی؛ اگر کاهشی مشاهده شد ⇒ توقف و بازگردانی).
5. **ذخیره دائمی**: `netfilter-persistent save` و سپس خواندن مجدد `rules.v4`/`rules.v6` برای تأیید.
6. **Dry Run**: پیش‌نمایش کامل فرمان‌ها بدون اجرا (مرحله ۱۵ ویزارد).
7. **بازگردانی**: حذف دقیقاً همان قاعده با `iptables -D` و ذخیره مجدد.

### ممنوعیت‌های مطلق

- `iptables -F` / `ip6tables -F` هرگز اجرا نمی‌شود.
- تغییر Policyهای پیش‌فرض INPUT/FORWARD/OUTPUT هرگز انجام نمی‌شود.
- هیچ Rule موجودی Flush/حذف نمی‌شود (تست‌های «حفظ قوانین موجود» این را اسناد می‌کنند).

## نقشه پورت‌ها

| پورت | نقش | وضعیت از اینترنت |
| --- | --- | --- |
| 80 | ACME HTTP-01 + Listener عمومی Caddy | باز (لازم برای تمدید گواهی) |
| 443 | Listener عمومی Caddy | **مسدود (IPv4+IPv6)** — دسترسی تنها از مسیر Inbound احراز هویت‌شده کاربران |
| 8443 | HTTPS داخلی Caddy | فقط `bind 127.0.0.1` روی خود VPS |
| 18080 | Portal تونل معکوس | فقط Loopback |
| پورت Inbound کاربران | همان Inbound فعلی سنایی | دست‌نخورده |
| سایر پورت‌ها (SSH، IPsec، DFR و…) | متعلق به کاربر | دست‌نخورده |
