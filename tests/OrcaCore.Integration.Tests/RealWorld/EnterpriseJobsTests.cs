using OrcaCore.Examples.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class EnterpriseJobsTests(JobDatabase database) : IClassFixture<JobDatabase>
{
    private Task Run(SqlJob job, string verify) =>
        new JobExecution(database, job, verify).CheckAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task InsuranceClaimsReserve() => Run(EnterpriseJobs.InsuranceClaimsReserve,
        """
        SELECT (SELECT count(*) FROM claim_review) = 100 AND (SELECT count(*) FROM reserve) = 900
          AND NOT EXISTS (SELECT FROM reserve r JOIN claim c ON r.claim_id=c.id
                          WHERE c.duplicate OR r.cents <> c.billed-2500)
          AND NOT EXISTS (SELECT FROM claim_review WHERE claim_id % 10 <> 0)
        """);

    [Fact]
    public Task HealthcareEncounterExport() => Run(EnterpriseJobs.HealthcareEncounterExport,
        """
        SELECT (SELECT count(*) FROM billing_queue) = 600
          AND (SELECT count(*) FROM correction WHERE reason='unsigned') = 250
          AND (SELECT count(*) FROM correction WHERE reason='missing payer') = 150
          AND NOT EXISTS (SELECT FROM billing_queue JOIN correction USING(id))
          AND NOT EXISTS (SELECT FROM billing_queue JOIN encounter USING(id) WHERE NOT signed OR encounter.payer IS NULL)
        """);

    [Fact]
    public Task MortgageEscrowReconciliation() => Run(EnterpriseJobs.MortgageEscrowReconciliation,
        """
        SELECT (SELECT sum(shortage) FROM escrow_review)=500000
          AND (SELECT sum(cents) FROM tax_payment)=7500000
          AND (SELECT count(*) FROM mortgage WHERE escrow=5000)=750
          AND (SELECT count(*) FROM mortgage WHERE escrow=8000)=250
          AND NOT EXISTS (SELECT FROM escrow_review JOIN tax_payment USING(id))
        """);

    [Fact]
    public Task EStoreInventoryAllocation() => Run(EnterpriseJobs.EStoreInventoryAllocation,
        """
        SELECT (SELECT count(*) FROM pick_list)=800
          AND (SELECT sum(available) FROM inventory)+(SELECT sum(units) FROM pick_list)=6600
          AND NOT EXISTS (SELECT FROM inventory WHERE available<>CASE WHEN id%5=0 THEN 1 ELSE 5 END)
        """);

    [Fact]
    public Task FintechMerchantSettlement() => Run(EnterpriseJobs.FintechMerchantSettlement,
        """
        SELECT count(*)=20 AND sum(gross)=1050000 AND sum(fees)=26250
          AND NOT EXISTS (SELECT merchant FROM settlement GROUP BY merchant HAVING sum(gross-fees)<>204750)
          FROM settlement
        """);

    [Fact]
    public Task BankPairedLedgerPosting() => Run(EnterpriseJobs.BankPairedLedgerPosting,
        """
        SELECT count(*)=2000 AND sum(cents) FILTER(WHERE account=20)=600500
          AND NOT EXISTS (SELECT transfer_id FROM posting GROUP BY transfer_id HAVING count(*)<>2 OR sum(cents)<>0)
          FROM posting
        """);
}
