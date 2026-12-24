-- สร้าง user สำหรับโปรแกรม (สิทธิ์เท่าที่ใช้จริง) รันด้วย root หลัง 01-schema.sql
-- เปลี่ยน CHANGE_ME เป็นรหัสผ่านของลูกค้ารายนี้ก่อนรัน แล้วใส่รหัสเดียวกันใน DB_PASSWORD
-- ถ้า DB อยู่เครื่องเดียวกับโปรแกรม ใช้ 'localhost' และ '127.0.0.1' แทน '%' ได้
CREATE USER IF NOT EXISTS 'tms'@'%' IDENTIFIED BY 'CHANGE_ME';
CREATE USER IF NOT EXISTS 'tms'@'localhost' IDENTIFIED BY 'CHANGE_ME';
GRANT SELECT, INSERT, UPDATE, DELETE ON tms_std.* TO 'tms'@'%';
GRANT SELECT, INSERT, UPDATE, DELETE ON tms_std.* TO 'tms'@'localhost';
FLUSH PRIVILEGES;
