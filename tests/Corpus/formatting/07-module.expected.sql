CREATE PROCEDURE dbo.p
    @a int,
    @b int = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT @a, @b
END
