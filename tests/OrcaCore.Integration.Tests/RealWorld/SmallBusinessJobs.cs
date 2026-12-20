namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class SmallBusinessJobs(JobDatabase database) : IClassFixture<JobDatabase>
{
    private Task Run(SqlJob job) =>
        new JobExecution(database, job, enterprise: false).CheckAsync(TestContext.Current.CancellationToken);

    [Fact]
    public Task InsuranceAgencyRenewalCalls() => Run(new SqlJob("agency-jun01",
        """
        CREATE TABLE policy(id int PRIMARY KEY, expires date, active bool);
        CREATE TABLE call_list(id int PRIMARY KEY REFERENCES policy, due date);
        INSERT INTO policy VALUES (1,'2026-06-01',true),(2,'2026-06-15',true),(3,'2026-06-16',true),
          (4,'2026-06-02',false),(5,'2026-05-31',true);
        """,
        """
        INSERT INTO call_list SELECT id,expires FROM policy
          WHERE active AND expires BETWEEN date '2026-06-01' AND date '2026-06-15';
        """,
        "SELECT array_agg(id ORDER BY id)=ARRAY[1,2] FROM call_list"));

    [Fact]
    public Task HealthcareClinicWaitlist() => Run(new SqlJob("clinic-slot7",
        """
        CREATE TABLE slot(id int PRIMARY KEY, booked_by int);
        CREATE TABLE waitlist(position int PRIMARY KEY, client int UNIQUE, available bool);
        INSERT INTO slot VALUES (7,NULL);
        INSERT INTO waitlist VALUES (1,101,false),(2,102,true),(3,103,true);
        """,
        """
        WITH next_client AS (
          SELECT client FROM waitlist WHERE available ORDER BY position LIMIT 1 FOR UPDATE
        ), booked AS (
          UPDATE slot SET booked_by=client FROM next_client WHERE id=7 AND booked_by IS NULL RETURNING booked_by
        ) DELETE FROM waitlist USING booked WHERE client=booked_by;
        """,
        """
        SELECT (SELECT booked_by FROM slot WHERE id=7)=102
          AND (SELECT array_agg(client ORDER BY position) FROM waitlist)=ARRAY[101,103]
        """));

    [Fact]
    public Task MortgageBrokerMissingDocuments() => Run(new SqlJob("broker-file42",
        """
        CREATE TABLE checklist(doc text PRIMARY KEY);
        CREATE TABLE received(file_id int, doc text, PRIMARY KEY(file_id,doc));
        CREATE TABLE follow_up(file_id int, doc text, PRIMARY KEY(file_id,doc));
        INSERT INTO checklist VALUES ('income'),('valuation'),('statement');
        INSERT INTO received VALUES (42,'income'),(42,'statement'),(43,'valuation');
        """,
        """
        INSERT INTO follow_up SELECT 42,c.doc FROM checklist c
          WHERE NOT EXISTS (SELECT FROM received r WHERE r.file_id=42 AND r.doc=c.doc);
        """,
        "SELECT count(*)=1 AND bool_and(file_id=42 AND doc='valuation') FROM follow_up"));

    [Fact]
    public Task EStoreReturnRestocking() => Run(new SqlJob("shop-return8",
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
        """
        SELECT (SELECT units FROM stock WHERE sku='cup')=6 AND (SELECT units FROM stock WHERE sku='tray')=1
          AND (SELECT array_agg(id) FROM damage_log)=ARRAY[83]
        """));

    [Fact]
    public Task FintechInvoicePayment() => Run(new SqlJob("freelance-receipt9",
        """
        CREATE TABLE invoice(id int PRIMARY KEY, due int CHECK(due>=0));
        CREATE TABLE processor_receipt(id int PRIMARY KEY, invoice_id int REFERENCES invoice, gross int, fee int);
        CREATE TABLE cashbook(receipt_id int PRIMARY KEY REFERENCES processor_receipt, net int, fee int);
        INSERT INTO invoice VALUES (11,35000);
        INSERT INTO processor_receipt VALUES (9,11,20000,550);
        """,
        """
        WITH applied AS (
          UPDATE invoice i SET due=i.due-p.gross FROM processor_receipt p
          WHERE p.id=9 AND i.id=p.invoice_id RETURNING p.id,p.gross,p.fee
        ) INSERT INTO cashbook SELECT id,gross-fee,fee FROM applied;
        """,
        """
        SELECT (SELECT due FROM invoice WHERE id=11)=15000
          AND (SELECT net=19450 AND fee=550 FROM cashbook WHERE receipt_id=9)
        """));

    [Fact]
    public Task BankDepositMatching() => Run(new SqlJob("shop-close-jun01",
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
        """
        SELECT array_agg(ref||'='||status ORDER BY ref)=ARRAY['A=matched','B=difference','C=missing','D=unknown']
          FROM deposit_check
        """));
}
