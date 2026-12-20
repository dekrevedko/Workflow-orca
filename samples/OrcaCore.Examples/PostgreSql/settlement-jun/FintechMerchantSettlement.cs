namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob FintechMerchantSettlement { get; } = new("settlement-jun", Partitioned: true,
        """
        CREATE TABLE capture(id int PRIMARY KEY, merchant int, cents int, reversed bool);
        CREATE TABLE settlement(merchant int, first_id int, gross bigint, fees bigint, PRIMARY KEY(merchant,first_id));
        INSERT INTO capture SELECT i, i%5, 1200, i%8=0 FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO settlement
          SELECT merchant,@lo,sum(cents),count(*)*30 FROM capture
          WHERE id BETWEEN @lo AND @hi AND NOT reversed GROUP BY merchant;
        """,
        "SELECT count(DISTINCT merchant) || ' merchants, ' || sum(gross - fees) || ' cents net' FROM settlement");
}
