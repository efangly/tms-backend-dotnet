# TMS Backend (.NET)

Backend ของระบบวัดอุณหภูมิ TMS: REST API + SSE สำหรับ frontend, poll อุปกรณ์วัดอุณหภูมิผ่าน TCP และ COM,
บันทึกลง MySQL/MariaDB, ตรวจ alert, ส่ง Legacy API + MQTT, และ archive ข้อมูลเก่าเป็นไฟล์ JSON รายวัน
รันเป็น Windows Service ติดตั้งด้วย Setup.exe

แยกมาจาก repo `tms-client-backend` ซึ่งยังเก็บเวอร์ชัน Go เดิมและประวัติ git ก่อนหน้านี้
คอมเมนต์ในโค้ดที่อ้าง `internal/...` หมายถึงไฟล์ Go ใน repo นั้น

| เรื่อง | ที่ |
|---|---|
| Build, ติดตั้ง, config `.env`, log, การทดสอบ, troubleshooting | [`dotnet/README.md`](dotnet/README.md) |
| เปลี่ยนเครื่องจาก Go → C# | [`dotnet/CUTOVER.md`](dotnet/CUTOVER.md) |
| โครงสร้างฐานข้อมูลสำหรับติดตั้งใหม่ (โปรแกรมไม่สร้างตารางเอง) | [`database/`](database/) |
| API ตาราง schedule | [`docs/schedule-api.md`](docs/schedule-api.md) |
| Postman collection | [`postman/`](postman/) |

## เริ่มต้นเร็ว

ต้องมี .NET SDK 10 และไฟล์ `.env` ที่ root (คัดลอกจาก `.env.example`)

```powershell
dotnet run --project dotnet\src\TmsBackend
dotnet test dotnet\TmsBackend.sln
powershell -ExecutionPolicy Bypass -File dotnet\build.ps1 -Version 3.0.0   # ต้องมี Inno Setup 6
powershell -ExecutionPolicy Bypass -File dotnet\e2e.ps1                    # ต้องมี Go และ e2e\.env.e2e
```

e2e ลบข้อมูลทุกแถวในตารางที่ใช้ ให้ชี้ไปที่ schema สำหรับเทสเท่านั้น
