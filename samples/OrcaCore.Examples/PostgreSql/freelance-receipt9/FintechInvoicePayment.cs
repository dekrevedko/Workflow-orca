namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob FintechInvoicePayment { get; } = new("freelance-receipt9", Partitioned: false,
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
        "SELECT 'Net ' || net || ' cents, fee ' || fee || ' cents' FROM cashbook");
}
