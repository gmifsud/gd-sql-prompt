/*  SSMS check: removes the two scratch databases that setup.sql created, and nothing else. */
USE master;
GO
IF DB_ID(N'SqlcCheck') IS NOT NULL
BEGIN
    ALTER DATABASE SqlcCheck SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE SqlcCheck;
END;
IF DB_ID(N'SqlcCheckWin') IS NOT NULL
BEGIN
    ALTER DATABASE SqlcCheckWin SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE SqlcCheckWin;
END;
GO
