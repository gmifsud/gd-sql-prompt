set nocount on;
select c.precision, count(*), cast(1 as INT) from sys.columns c group by c.precision;
merge dbo.Orders as t using dbo.Orders as s on t.Id = s.Id when matched then update set Title = case when s.Shipped is null then N'open' else s.Title end when not matched then insert (Id, CustomerId, Placed, Code, Title) values (s.Id, s.CustomerId, s.Placed, s.Code, s.Title);
