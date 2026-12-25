using SqlCompanion.History;

namespace SqlCompanion.History.Tests;

/// <summary>Passwords are replaced before anything is stored. Every secret here is spelled <c>hunter2</c>.</summary>
public sealed class SecretMaskTests
{
    [Theory]
    [InlineData("CREATE LOGIN a WITH PASSWORD = 'hunter2';", "CREATE LOGIN a WITH PASSWORD = '***';")]
    [InlineData("CREATE LOGIN a WITH PASSWORD=N'hunter2' MUST_CHANGE;", "CREATE LOGIN a WITH PASSWORD=N'***' MUST_CHANGE;")]
    [InlineData("ALTER LOGIN a WITH PASSWORD = 'hunter2' OLD_PASSWORD = 'hunter2';", "ALTER LOGIN a WITH PASSWORD = '***' OLD_PASSWORD = '***';")]
    [InlineData("CREATE LOGIN a WITH PASSWORD = 0xABCD HASHED;", "CREATE LOGIN a WITH PASSWORD = 0x00 HASHED;")]
    [InlineData("CREATE LOGIN a WITH PASSWORD /* c */ = -- d\n 'hunter2'", "CREATE LOGIN a WITH PASSWORD /* c */ = -- d\n '***'")]
    [InlineData("CREATE DATABASE SCOPED CREDENTIAL c WITH IDENTITY = 'me', SECRET = 'hunter2';", "CREATE DATABASE SCOPED CREDENTIAL c WITH IDENTITY = 'me', SECRET = '***';")]
    [InlineData("CREATE MASTER KEY ENCRYPTION BY PASSWORD = 'hunter2';", "CREATE MASTER KEY ENCRYPTION BY PASSWORD = '***';")]
    [InlineData("OPEN MASTER KEY DECRYPTION BY PASSWORD = 'hunter2';", "OPEN MASTER KEY DECRYPTION BY PASSWORD = '***';")]
    [InlineData("EXEC sp_addlinkedsrvlogin @rmtuser = 'sa', @rmtpassword = 'hunter2';", "EXEC sp_addlinkedsrvlogin @rmtuser = 'sa', @rmtpassword = '***';")]
    [InlineData("SET @Password = 'hunter' + 'hunter2';", "SET @Password = '***' + '***';")]
    [InlineData("DECLARE @pwd nvarchar(50) = N'hunter2';", "DECLARE @pwd nvarchar(50) = N'***';")]
    [InlineData("CREATE PROC p @pwd dbo.Secret NOT NULL = 'hunter2' AS SELECT 1;", "CREATE PROC p @pwd dbo.Secret NOT NULL = '***' AS SELECT 1;")]
    [InlineData("DECLARE @apiSecret AS varchar(max) = 'hunter2';", "DECLARE @apiSecret AS varchar(max) = '***';")]
    [InlineData("UPDATE u SET [Password] = 'hunter2' WHERE Id = 1;", "UPDATE u SET [Password] = '***' WHERE Id = 1;")]
    [InlineData("CREATE LOGIN a WITH PASSWORD = \"hunter2\";", "CREATE LOGIN a WITH PASSWORD = \"***\";")]
    [InlineData("CREATE LOGIN a WITH PASSWORD = 'it''s hunter2';", "CREATE LOGIN a WITH PASSWORD = '***';")]
    [InlineData("CREATE LOGIN a WITH PASSWORD = 'hunter2", "CREATE LOGIN a WITH PASSWORD = '***'")] // not closed yet
    public void AssignedSecrets_AreMasked(string sql, string expected) => Assert.Equal(expected, SecretMask.Apply(sql).Text);

    [Theory]
    [InlineData("SELECT * FROM OPENROWSET('MSOLEDBSQL', 'Server=s;UID=sa;PWD=hunter2;', 'SELECT 1')", "SELECT * FROM OPENROWSET('MSOLEDBSQL', 'Server=s;UID=sa;PWD=***;', 'SELECT 1')")]
    [InlineData("SET @c = N'Server=s;Password = \"hunter2;x\";Encrypt=true';", "SET @c = N'Server=s;Password = ***;Encrypt=true';")]
    [InlineData("SET @c = 'AccountName=a;AccountKey=hunter2==';", "SET @c = 'AccountName=a;AccountKey=***';")]
    [InlineData("EXEC ('CREATE LOGIN a WITH PASSWORD = ''hunter2'', CHECK_POLICY = OFF');", "EXEC ('CREATE LOGIN a WITH PASSWORD = ***, CHECK_POLICY = OFF');")]
    [InlineData("SET @c = 'Server=s;Password=\"hunter\"\"2\";Encrypt=true';", "SET @c = 'Server=s;Password=***;Encrypt=true';")] // quotes doubled inside quotes
    [InlineData("SET @c = 'Server=s;PWD={hunter}}2};Encrypt=yes';", "SET @c = 'Server=s;PWD=***;Encrypt=yes';")]
    [InlineData("SET @c = 'Server=s;PWD=it''s-hunter2;Encrypt=true';", "SET @c = 'Server=s;PWD=***;Encrypt=true';")]
    [InlineData("SET @c = 'Server=s;PWD=\"hunter2';", "SET @c = 'Server=s;PWD=***';")] // not closed yet
    [InlineData("SET @c = 'Server=s;PWD=hunter\"2;x=1';", "SET @c = 'Server=s;PWD=***;x=1';")]
    [InlineData("EXEC ('CREATE LOGIN a WITH PASSWORD = ''it''''s hunter2'', CHECK_POLICY = OFF');", "EXEC ('CREATE LOGIN a WITH PASSWORD = ***, CHECK_POLICY = OFF');")]
    [InlineData("EXEC ('SELECT * FROM OPENROWSET(''X'', ''UID=sa;PWD=hunter2'', ''SELECT 1'')');", "EXEC ('SELECT * FROM OPENROWSET(''X'', ''UID=sa;PWD=***'', ''SELECT 1'')');")] // ends with the inner string
    [InlineData("EXEC ('SET @c = ''UID=sa;PWD=it''''s-hunter2;x=1'';');", "EXEC ('SET @c = ''UID=sa;PWD=***;x=1'';');")]
    public void SecretsInsideStrings_AreMasked(string sql, string expected) => Assert.Equal(expected, SecretMask.Apply(sql).Text);

    [Theory]
    [InlineData("SELECT * FROM dbo.Customer WHERE Name = 'hunter2';")]
    [InlineData("SELECT Password FROM dbo.Login;")]
    [InlineData("SELECT 'your password has expired' AS Message;")]
    [InlineData("SELECT PasswordHash, 'x' FROM dbo.Login WHERE PasswordDate = '2026-01-01';")]
    [InlineData("DECLARE @pwd nvarchar(50); SET @x = 'kept';")]
    [InlineData("SELECT * FROM t WHERE Password = @p AND Name = 'kept';")]
    [InlineData("SELECT @pwd FROM dbo.Users WHERE Name = 'Alice';")]
    [InlineData("SELECT * FROM t WHERE Password = @pwd AND Name = 'Alice';")]
    [InlineData("")]
    public void EverythingElse_IsLeftExactlyAsWritten(string sql)
    {
        var result = SecretMask.Apply(sql);

        Assert.Same(sql, result.Text);
        Assert.False(result.IsMasked);
    }

    [Fact]
    public void Offsets_AreMovedWithTheText()
    {
        const string sql = "PASSWORD = 'hunter2'; SELECT 1; PASSWORD = 'hunter2'; SELECT 2;";
        var result = SecretMask.Apply(sql);

        Assert.True(result.IsMasked);
        Assert.Equal(0, result.Map(0));
        foreach (var statement in new[] { "SELECT 1;", "SELECT 2;" })
        {
            var start = sql.IndexOf(statement, StringComparison.Ordinal);
            Assert.Equal(statement, result.Text[result.Map(start)..result.Map(start + statement.Length)]);
        }

        Assert.InRange(result.Map(sql.IndexOf("hunter2", StringComparison.Ordinal) + 5), 11, 16); // inside the mask: stays inside it
        Assert.Equal(result.Text.Length, result.Map(sql.Length));
    }
}
