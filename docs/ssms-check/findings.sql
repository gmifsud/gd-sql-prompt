SET NOEXEC ON; -- nothing below runs, even if you press F5
GO
DELETE FROM dbo.Orders;
GO
SELECT Id FROM dbo.Orders WHERE Shipped = NULL;
SELECT Id FROM dbo.Orders WHERE Shipped <> NULL;
GO
SELECT Id FROM dbo.Custmers;
GO
DECLARE @used int = 1, @unused int;
PRINT @used;
GO
SELECT Id FROM dbo.Orders WHERE YEAR(Placed) = 2026;
SELECT Id FROM dbo.Orders WHERE CAST(Placed AS date) = '20260105'; -- no mark: SQL Server can search this
SELECT Id FROM dbo.Orders WHERE Title LIKE N'%x';
SELECT Id FROM dbo.Orders WHERE Code = 5;
SELECT Id FROM dbo.Orders WHERE Code = N'5';
GO
