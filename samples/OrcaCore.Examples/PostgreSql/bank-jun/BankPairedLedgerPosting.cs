namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob BankPairedLedgerPosting { get; } = new("bank-jun", Partitioned: true,
        """
        CREATE TABLE transfer(id int PRIMARY KEY, debit int, credit int, cents int CHECK(cents>0));
        CREATE TABLE posting(transfer_id int REFERENCES transfer, account int, cents int, PRIMARY KEY(transfer_id,account));
        INSERT INTO transfer SELECT i,10,20,100+i FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO posting SELECT id,debit,-cents FROM transfer WHERE id BETWEEN @lo AND @hi;
        INSERT INTO posting SELECT id,credit,cents FROM transfer WHERE id BETWEEN @lo AND @hi;
        """,
        "SELECT count(*) || ' ledger entries' FROM posting");
}
