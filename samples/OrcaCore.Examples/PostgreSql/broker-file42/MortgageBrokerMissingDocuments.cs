namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob MortgageBrokerMissingDocuments { get; } = new("broker-file42", Partitioned: false,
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
        "SELECT coalesce(string_agg('Request ' || doc || ' for file ' || file_id, ', ' ORDER BY doc), 'File complete') FROM follow_up");
}
