using OrcaCore.Examples.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class SmallBusinessJobsTests(JobDatabase database) : IClassFixture<JobDatabase>
{
    private Task Run(SqlJob job, string verify) =>
        new JobExecution(database, job, verify).CheckAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task InsuranceAgencyRenewalCalls() => Run(SmallBusinessJobs.InsuranceAgencyRenewalCalls,
        "SELECT array_agg(id ORDER BY id)=ARRAY[1,2] FROM call_list");

    [Fact]
    public Task HealthcareClinicWaitlist() => Run(SmallBusinessJobs.HealthcareClinicWaitlist,
        """
        SELECT (SELECT booked_by FROM slot WHERE id=7)=102
          AND (SELECT array_agg(client ORDER BY position) FROM waitlist)=ARRAY[101,103]
        """);

    [Fact]
    public Task MortgageBrokerMissingDocuments() => Run(SmallBusinessJobs.MortgageBrokerMissingDocuments,
        "SELECT count(*)=1 AND bool_and(file_id=42 AND doc='valuation') FROM follow_up");

    [Fact]
    public Task EStoreReturnRestocking() => Run(SmallBusinessJobs.EStoreReturnRestocking,
        """
        SELECT (SELECT units FROM stock WHERE sku='cup')=6 AND (SELECT units FROM stock WHERE sku='tray')=1
          AND (SELECT array_agg(id) FROM damage_log)=ARRAY[83]
        """);

    [Fact]
    public Task FintechInvoicePayment() => Run(SmallBusinessJobs.FintechInvoicePayment,
        """
        SELECT (SELECT due FROM invoice WHERE id=11)=15000
          AND (SELECT net=19450 AND fee=550 FROM cashbook WHERE receipt_id=9)
        """);

    [Fact]
    public Task BankDepositMatching() => Run(SmallBusinessJobs.BankDepositMatching,
        """
        SELECT array_agg(ref||'='||status ORDER BY ref)=ARRAY['A=matched','B=difference','C=missing','D=unknown']
          FROM deposit_check
        """);
}
