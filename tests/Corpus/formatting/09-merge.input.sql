merge dbo.Target as t using dbo.Source as s on t.Id = case when s.Kind = 1 then s.Id else s.OldId end
when matched and case when s.Flag = 1 then 1 else 0 end = 1 then update set t.A = case when s.A = 1 then s.B else null end, t.B = case s.State when 'x' then case when s.C is null then 0 else 1 end end, t.C = null
when not matched by target then insert (Id, A) values (s.Id, case when s.A = 1 then s.B end)
when not matched by source then delete
output $action, case when inserted.Id is null then 'gone' else 'here' end;
select 1;
