namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob InsuranceAgencyRenewalCalls { get; } = new("agency-jun01", Partitioned: false,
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
        "SELECT 'Call policies ' || string_agg(id::text, ', ' ORDER BY id) FROM call_list");
}
