-- Offline rehearsal only. This is deliberately restricted to the operator drill.
-- The source workers have exited and cannot connect to the restore target.
begin;
do $rotation$
declare
    original uuid;
    replacement uuid := gen_random_uuid();
    instant timestamptz := clock_timestamp();
begin
    if current_database() <> 'recovery' or current_user <> 'restore_role'
       or exists (select 1 from pg_roles where rolname in ('worker', 'ingress', 'operator_role')
                  and has_database_privilege(rolname, current_database(), 'connect'))
       or exists (select 1 from pg_stat_activity where datname = current_database()
                  and pid <> pg_backend_pid() and backend_type = 'client backend') then
        raise exception 'Restore target is not isolated';
    end if;
    lock table drill.orcacore_execution_store, drill.orcacore_instance_authority in access exclusive mode;
    select incarnation into strict original from drill.orcacore_execution_store where protocol = 2;
    if original = replacement or not exists (select 1 from drill.orcacore_instance_authority)
       or exists (select 1 from drill.orcacore_instance_authority
                  where (payload::jsonb->>'Store')::uuid is distinct from original
                     or (payload::jsonb->>'Instance')::uuid is distinct from instance_id) then
        raise exception 'Unexpected authority history';
    end if;

    -- Keep floors, epochs, controls, absolute deadlines, protection and all dispatch evidence.
    -- Never translate a physical supervisor's identity to the new incarnation.
    update drill.orcacore_execution_store set incarnation = replacement;
    with targets as (
        select instance_id, (payload::jsonb->>'Epoch')::bigint > 0 and
               not (payload::jsonb->>'Purged')::boolean and
               (not (payload::jsonb->>'Terminal')::boolean or
                (payload::jsonb->>'CleanupPending')::boolean or
                 jsonb_array_length(payload::jsonb->'PendingConfirmations') > 0) as due
        from drill.orcacore_instance_authority
    )
    update drill.orcacore_instance_authority a
       set recover_at = case when due then instant end,
           payload = (a.payload::jsonb || jsonb_build_object(
               'Store', replacement, 'Current', null, 'DrivePending', due,
               'RecoverAt', case when due then instant end))::text
      from targets where a.instance_id = targets.instance_id;
    if exists (select 1 from drill.orcacore_instance_authority where
               (payload::jsonb->>'Store')::uuid is distinct from replacement
               or payload::jsonb->>'Current' is not null
               or (payload::jsonb->>'RecoverAt')::timestamptz is distinct from recover_at) then
        raise exception 'Incomplete authority rotation';
    end if;
end
$rotation$;
commit;
select incarnation from drill.orcacore_execution_store where protocol = 2;
