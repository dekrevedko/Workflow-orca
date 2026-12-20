namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob EStoreReturnRestocking { get; } = new("shop-return8", Partitioned: false,
        """
        CREATE TABLE stock(sku text PRIMARY KEY, units int);
        CREATE TABLE return_line(id int PRIMARY KEY, sku text REFERENCES stock, saleable bool);
        CREATE TABLE damage_log(id int PRIMARY KEY REFERENCES return_line);
        INSERT INTO stock VALUES ('cup',4),('tray',1);
        INSERT INTO return_line VALUES (81,'cup',true),(82,'cup',true),(83,'tray',false);
        """,
        """
        UPDATE stock SET units=units+qty FROM
          (SELECT sku,count(*) AS qty FROM return_line WHERE saleable GROUP BY sku) r WHERE stock.sku=r.sku;
        INSERT INTO damage_log SELECT id FROM return_line WHERE NOT saleable;
        """,
        "SELECT string_agg(sku || '=' || units, ', ' ORDER BY sku) FROM stock");
}
