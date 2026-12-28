MERGE dbo.Target AS t
using dbo.Source AS s
ON t.Id = CASE WHEN s.Kind = 1 THEN s.Id ELSE s.OldId END
WHEN matched AND CASE WHEN s.Flag = 1 THEN 1 ELSE 0 END = 1 THEN UPDATE
    SET
        t.A = CASE WHEN s.A = 1 THEN s.B ELSE NULL END,
        t.B = CASE s.State WHEN 'x' THEN CASE WHEN s.C IS NULL THEN 0 ELSE 1 END END,
        t.C = NULL
WHEN NOT matched BY target THEN INSERT (Id, A)
    VALUES (s.Id, CASE WHEN s.A = 1 THEN s.B END)
WHEN NOT matched BY source THEN DELETE
output $action, CASE WHEN inserted.Id IS NULL THEN 'gone' ELSE 'here' END;
SELECT 1;
