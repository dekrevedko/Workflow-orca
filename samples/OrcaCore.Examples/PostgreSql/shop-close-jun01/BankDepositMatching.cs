namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob BankDepositMatching { get; } = new("shop-close-jun01", Partitioned: false,
        """
        CREATE TABLE till_close(ref text PRIMARY KEY, cents int);
        CREATE TABLE bank_feed(ref text PRIMARY KEY, cents int);
        CREATE TABLE deposit_check(ref text PRIMARY KEY, status text);
        INSERT INTO till_close VALUES ('A',5000),('B',8000),('C',5000);
        INSERT INTO bank_feed VALUES ('A',5000),('B',7800),('D',5000);
        """,
        """
        INSERT INTO deposit_check SELECT ref, CASE
          WHEN t.cents IS NULL THEN 'unknown' WHEN b.cents IS NULL THEN 'missing'
          WHEN t.cents=b.cents THEN 'matched' ELSE 'difference' END
          FROM till_close t FULL JOIN bank_feed b USING(ref);
        """,
        "SELECT string_agg(ref || '=' || status, ', ' ORDER BY ref) FROM deposit_check");
}
