namespace OrcaCore.Examples.PostgreSql;

public static partial class EnterpriseJobs
{
    public static SqlJob HealthcareEncounterExport { get; } = new("encounters-jun", Partitioned: true,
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
        "SELECT count(*) || ' encounters ready' FROM billing_queue");
}
