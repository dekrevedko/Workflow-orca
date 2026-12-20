namespace OrcaCore.Examples.PostgreSql;

public static partial class SmallBusinessJobs
{
    public static SqlJob HealthcareClinicWaitlist { get; } = new("clinic-slot7", Partitioned: false,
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
        "SELECT 'Slot ' || id || ' booked for client ' || booked_by FROM slot");
}
