-- TMS Backend 3.0.0 : สร้างฐานข้อมูลและตาราง (MariaDB)
-- รันครั้งเดียวบนเครื่อง DB ใหม่:  mariadb -u root -p < 01-schema.sql
-- ถ้าใช้ชื่อฐานข้อมูลอื่น ให้แก้ 2 บรรทัดล่างนี้ และ DB_NAME ใน .env
CREATE DATABASE IF NOT EXISTS tms_std CHARACTER SET tis620 COLLATE tis620_thai_ci;
USE tms_std;

CREATE TABLE IF NOT EXISTS `master_machine` (
  `machine_ip` varchar(20) NOT NULL,
  `probe_no` tinyint(4) NOT NULL DEFAULT 1,
  `probe_all` tinyint(4) DEFAULT 1,
  `machine_name` varchar(50) NOT NULL,
  `color` varchar(20) DEFAULT '000000',
  `chkOnline` char(1) DEFAULT '0',
  `chkSms` char(1) DEFAULT '0',
  `chkMail` char(1) DEFAULT '0',
  `chkMon` char(1) DEFAULT '0',
  `chkLine` char(1) DEFAULT '0',
  `chkReport` char(1) DEFAULT '0',
  `min_temp` float DEFAULT NULL,
  `max_temp` float DEFAULT NULL,
  `adj_temp` float DEFAULT 0,
  `sType` char(1) DEFAULT 't' COMMENT 't=Temp/h=Humudity/p=Power',
  PRIMARY KEY (`machine_ip`,`probe_no`)
) ENGINE=InnoDB DEFAULT CHARSET=tis620 COLLATE=tis620_thai_ci;

CREATE TABLE IF NOT EXISTS `temp_log` (
  `machine_ip` varchar(15) NOT NULL,
  `probe_no` tinyint(4) NOT NULL DEFAULT 1,
  `mcu_id` varchar(200) DEFAULT NULL,
  `temp_value` float DEFAULT NULL,
  `real_value` int(5) unsigned DEFAULT NULL,
  `status` varchar(8) DEFAULT NULL,
  `send_time` datetime DEFAULT NULL,
  `insert_time` datetime NOT NULL,
  `sDate` varchar(8) DEFAULT NULL,
  `sTime` varchar(2) DEFAULT NULL,
  PRIMARY KEY (`machine_ip`,`probe_no`,`insert_time`)
) ENGINE=MyISAM DEFAULT CHARSET=tis620 COLLATE=tis620_thai_ci;

CREATE TABLE IF NOT EXISTS `temp_error` (
  `machine_ip` varchar(15) NOT NULL,
  `probe_no` tinyint(4) NOT NULL DEFAULT 1,
  `machine_name` varchar(50) DEFAULT NULL,
  `temp_value` float DEFAULT NULL,
  `error_time` datetime NOT NULL,
  `sms_status` tinyint(4) DEFAULT 0 COMMENT '0=Default/1=Process/2=Finished/9=NoAlert',
  `sms_send_time` datetime DEFAULT NULL,
  `sms_send_status` tinyint(4) DEFAULT NULL,
  `mail_status` tinyint(4) DEFAULT 0 COMMENT '0=Default/1=Process/2=Finished/9=NoAlert',
  `mail_send_time` datetime DEFAULT NULL,
  `mail_send_status` tinyint(4) DEFAULT NULL,
  `line_status` tinyint(4) DEFAULT 0 COMMENT '0=Default/1=Process/2=Finished/9=NoAlert',
  `line_send_time` datetime DEFAULT NULL,
  `line_send_status` tinyint(4) DEFAULT 0 COMMENT '0=default/1=send finished/2=send failed/9=stop resend',
  `min_temp` float DEFAULT NULL,
  `max_temp` float DEFAULT NULL,
  `mon_status` tinyint(4) DEFAULT 0 COMMENT '0=Default/1=Process/2=Finished/9=NoAlert',
  `mail_count` tinyint(4) DEFAULT 0,
  `sms_count` tinyint(4) DEFAULT 0,
  `line_count` tinyint(4) DEFAULT 0,
  `sType` char(1) DEFAULT 't',
  `temp_status` char(1) DEFAULT 'p' COMMENT 'p=process,f=finish/Status of Alert',
  `error_type` char(1) DEFAULT 'o' COMMENT 'o=Over,n=Normal/Status of error',
  PRIMARY KEY (`machine_ip`,`probe_no`,`error_time`)
) ENGINE=MyISAM DEFAULT CHARSET=tis620 COLLATE=tis620_thai_ci;

CREATE TABLE IF NOT EXISTS `temp_log_archive` (
  `machine_ip` varchar(15) NOT NULL DEFAULT '',
  `probe_no` bigint(1) NOT NULL DEFAULT 0,
  `mcu_id` varchar(50) DEFAULT NULL,
  `temp_value` double DEFAULT NULL,
  `real_value` bigint(20) DEFAULT NULL,
  `status` varchar(8) DEFAULT NULL,
  `send_time` datetime DEFAULT NULL,
  `insert_time` datetime NOT NULL,
  `sDate` varchar(8) DEFAULT NULL,
  `sTime` varchar(8) DEFAULT NULL,
  PRIMARY KEY (`machine_ip`,`probe_no`,`insert_time`)
) ENGINE=InnoDB DEFAULT CHARSET=tis620 COLLATE=tis620_thai_ci;

CREATE TABLE IF NOT EXISTS `archive_manifest` (
  `id` bigint(20) NOT NULL AUTO_INCREMENT,
  `source_table` varchar(50) DEFAULT NULL,
  `period_date` varchar(50) DEFAULT NULL,
  `file_path` varchar(255) DEFAULT NULL,
  `row_count` bigint(20) DEFAULT NULL,
  `archived_at` datetime DEFAULT NULL,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uidx_archive_period` (`source_table`,`period_date`)
) ENGINE=InnoDB DEFAULT CHARSET=tis620 COLLATE=tis620_thai_ci;
