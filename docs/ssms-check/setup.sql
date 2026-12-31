/*  SSMS check: creates two scratch databases, SqlcCheck and SqlcCheckWin, with a few rows each.
    Run it once on a local or test server (F5). It stops if either name is taken. cleanup.sql removes both. */
SET NOCOUNT ON;
IF DB_ID(N'SqlcCheck') IS NOT NULL OR DB_ID(N'SqlcCheckWin') IS NOT NULL
BEGIN
    RAISERROR(N'SqlcCheck or SqlcCheckWin exists already. Nothing was changed. Run cleanup.sql first if they are left over from an earlier check.', 16, 1);
    SET NOEXEC ON;
END;
GO
CREATE DATABASE SqlcCheck COLLATE SQL_Latin1_General_CP1_CI_AS;
GO
CREATE DATABASE SqlcCheckWin COLLATE Latin1_General_100_CI_AS;
GO
USE SqlcCheck;
GO
CREATE TABLE dbo.Customers (Id int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL);
CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customers (Id), Placed datetime NOT NULL, Shipped datetime NULL, Code varchar(20) NOT NULL, Title nvarchar(50) NOT NULL);
INSERT INTO dbo.Customers (Id, Name) VALUES (1, N'Ada'), (2, N'Grace');
INSERT INTO dbo.Orders (Id, CustomerId, Placed, Shipped, Code, Title) VALUES (1, 1, '20260105', '20260107', '5', N'First'), (2, 2, '20260203', NULL, '7', N'Second');
GO
USE SqlcCheckWin;
GO
CREATE TABLE dbo.Customers (Id int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL);
CREATE TABLE dbo.Orders (Id int NOT NULL PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customers (Id), Placed datetime NOT NULL, Shipped datetime NULL, Code varchar(20) NOT NULL, Title nvarchar(50) NOT NULL);
CREATE TABLE dbo.OnlyInWin (Id int NOT NULL PRIMARY KEY);
GO
USE master;
GO
SET NOEXEC OFF;
GO
