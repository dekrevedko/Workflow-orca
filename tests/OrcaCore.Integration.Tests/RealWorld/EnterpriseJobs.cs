namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class EnterpriseJobs(JobDatabase database) : IClassFixture<JobDatabase>
{
    private Task Run(SqlJob job) =>
        new JobExecution(database, job, enterprise: true).CheckAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task InsuranceClaimsReserve() => Run(new SqlJob("claims-jun",
        """
        CREATE TABLE claim(id int PRIMARY KEY, billed int, duplicate bool);
        CREATE TABLE reserve(claim_id int PRIMARY KEY REFERENCES claim, cents int CHECK(cents >= 0));
        CREATE TABLE claim_review(claim_id int PRIMARY KEY REFERENCES claim);
        INSERT INTO claim SELECT i, 10000 + i, i % 10 = 0 FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO claim_review SELECT id FROM claim WHERE id BETWEEN @lo AND @hi AND duplicate;
        INSERT INTO reserve SELECT id, billed - 2500 FROM claim WHERE id BETWEEN @lo AND @hi AND NOT duplicate;
        """,
        """
        SELECT (SELECT count(*) FROM claim_review) = 100 AND (SELECT count(*) FROM reserve) = 900
          AND NOT EXISTS (SELECT FROM reserve r JOIN claim c ON r.claim_id=c.id
                          WHERE c.duplicate OR r.cents <> c.billed-2500)
          AND NOT EXISTS (SELECT FROM claim_review WHERE claim_id % 10 <> 0)
        """));

    [Fact]
    public Task HealthcareEncounterExport() => Run(new SqlJob("encounters-jun",
        """
        CREATE TABLE encounter(id int PRIMARY KEY, payer text, signed bool);
        CREATE TABLE billing_queue(id int PRIMARY KEY REFERENCES encounter, payer text NOT NULL);
        CREATE TABLE correction(id int PRIMARY KEY REFERENCES encounter, reason text);
        INSERT INTO encounter SELECT i, CASE WHEN i%5<>0 THEN 'P1' END, i%4<>0 FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO billing_queue SELECT id,payer FROM encounter
          WHERE id BETWEEN @lo AND @hi AND signed AND payer IS NOT NULL;
        INSERT INTO correction SELECT id, CASE WHEN NOT signed THEN 'unsigned' ELSE 'missing payer' END
          FROM encounter WHERE id BETWEEN @lo AND @hi AND (NOT signed OR payer IS NULL);
        """,
        """
        SELECT (SELECT count(*) FROM billing_queue) = 600
          AND (SELECT count(*) FROM correction WHERE reason='unsigned') = 250
          AND (SELECT count(*) FROM correction WHERE reason='missing payer') = 150
          AND NOT EXISTS (SELECT FROM billing_queue JOIN correction USING(id))
          AND NOT EXISTS (SELECT FROM billing_queue JOIN encounter USING(id) WHERE NOT signed OR encounter.payer IS NULL)
        """));

    [Fact]
    public Task MortgageEscrowReconciliation() => Run(new SqlJob("escrow-jun",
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
        """
        SELECT (SELECT sum(shortage) FROM escrow_review)=500000
          AND (SELECT sum(cents) FROM tax_payment)=7500000
          AND (SELECT count(*) FROM mortgage WHERE escrow=5000)=750
          AND (SELECT count(*) FROM mortgage WHERE escrow=8000)=250
          AND NOT EXISTS (SELECT FROM escrow_review JOIN tax_payment USING(id))
        """));

    [Fact]
    public Task EStoreInventoryAllocation() => Run(new SqlJob("warehouse-jun",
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
        """
        SELECT (SELECT count(*) FROM pick_list)=800
          AND (SELECT sum(available) FROM inventory)+(SELECT sum(units) FROM pick_list)=6600
          AND NOT EXISTS (SELECT FROM inventory WHERE available<>CASE WHEN id%5=0 THEN 1 ELSE 5 END)
        """));

    [Fact]
    public Task FintechMerchantSettlement() => Run(new SqlJob("settlement-jun",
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
        """
        SELECT count(*)=20 AND sum(gross)=1050000 AND sum(fees)=26250
          AND NOT EXISTS (SELECT merchant FROM settlement GROUP BY merchant HAVING sum(gross-fees)<>204750)
          FROM settlement
        """));

    [Fact]
    public Task BankPairedLedgerPosting() => Run(new SqlJob("bank-jun",
        """
        CREATE TABLE transfer(id int PRIMARY KEY, debit int, credit int, cents int CHECK(cents>0));
        CREATE TABLE posting(transfer_id int REFERENCES transfer, account int, cents int, PRIMARY KEY(transfer_id,account));
        INSERT INTO transfer SELECT i,10,20,100+i FROM generate_series(1,1000) i;
        """,
        """
        INSERT INTO posting SELECT id,debit,-cents FROM transfer WHERE id BETWEEN @lo AND @hi;
        INSERT INTO posting SELECT id,credit,cents FROM transfer WHERE id BETWEEN @lo AND @hi;
        """,
        """
        SELECT count(*)=2000 AND sum(cents) FILTER(WHERE account=20)=600500
          AND NOT EXISTS (SELECT transfer_id FROM posting GROUP BY transfer_id HAVING count(*)<>2 OR sum(cents)<>0)
          FROM posting
        """));
}
