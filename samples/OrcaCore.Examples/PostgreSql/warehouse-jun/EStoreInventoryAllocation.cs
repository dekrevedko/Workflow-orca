namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob EStoreInventoryAllocation { get; } = new("warehouse-jun", Partitioned: true,
        """
        CREATE TABLE inventory(id int PRIMARY KEY, available int CHECK(available>=0));
        CREATE TABLE demand(id int PRIMARY KEY REFERENCES inventory, units int);
        CREATE TABLE pick_list(id int PRIMARY KEY REFERENCES demand, units int);
        INSERT INTO inventory SELECT i, CASE WHEN i%5=0 THEN 1 ELSE 8 END FROM generate_series(1,1000) i;
        INSERT INTO demand SELECT id,3 FROM inventory;
        """,
        """
        WITH reserved AS (
          UPDATE inventory i SET available=i.available-d.units FROM demand d
          WHERE i.id=d.id AND i.id BETWEEN @lo AND @hi AND i.available>=d.units RETURNING i.id,d.units
        ) INSERT INTO pick_list SELECT * FROM reserved;
        """,
        "SELECT count(*) || ' picks' FROM pick_list");
}
