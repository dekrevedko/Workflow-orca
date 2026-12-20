namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob MortgageEscrowReconciliation { get; } = new("escrow-jun", Partitioned: true,
        """
        CREATE TABLE mortgage(id int PRIMARY KEY, escrow int, tax_bill int);
        CREATE TABLE escrow_review(id int PRIMARY KEY REFERENCES mortgage, shortage int CHECK(shortage>0));
        CREATE TABLE tax_payment(id int PRIMARY KEY REFERENCES mortgage, cents int);
        INSERT INTO mortgage SELECT i, CASE WHEN i%4=0 THEN 8000 ELSE 15000 END, 10000 FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO escrow_review SELECT id,tax_bill-escrow FROM mortgage WHERE id BETWEEN @lo AND @hi AND escrow<tax_bill;
        WITH debited AS (
          UPDATE mortgage SET escrow=escrow-tax_bill WHERE id BETWEEN @lo AND @hi AND escrow>=tax_bill
          RETURNING id,tax_bill
        ) INSERT INTO tax_payment SELECT * FROM debited;
        """,
        "SELECT count(*) || ' tax payments' FROM tax_payment");
}
