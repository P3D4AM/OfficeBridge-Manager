# OfficeBridge Manager 1.3.0

نسخه آزمایشی برای بررسی ویزارد ویندوز/VPS، نصب آفلاین Xray، تولید Caddyfile و افزودن قوانین UFW.

## محتویات
- `officebridge_manager_v1.3.0.py`: سورس برنامه
- `OfficeBridge_Manager_Build_v1.3.0.ps1`: ساخت EXE و در صورت وجود Inno Setup، Setup
- `OfficeBridge_Manager_Setup_v1.3.0.iss`: اسکریپت Inno Setup
- `OfficeBridge_Manager_User_Guide_v1.3.0.md`: راهنما و محدودیت‌ها
- `test_officebridge_v1.3.0_static.py`: تست‌های ایستای سورس

## هشدار نسخه
این نسخه هنوز GUI واقعی یا اتصال SSH به VPS واقعی را پشت سر نگذاشته است. ابتدا روی Windows آزمایشی و VPS غیرعملیاتی تست شود. نصب Xray آفلاین به ZIP معتبر و SHA-256 مورد اعتماد نیاز دارد. بسته Xray داخل EXE نیست.
