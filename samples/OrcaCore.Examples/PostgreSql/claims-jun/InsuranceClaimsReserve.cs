namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob InsuranceClaimsReserve { get; } = new("claims-jun", Partitioned: true,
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
        "SELECT count(*) || ' reserves' FROM reserve");
}
