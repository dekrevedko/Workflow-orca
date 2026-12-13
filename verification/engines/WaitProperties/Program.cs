using OrcaCore.Verification;
using OrcaCore.Verification.WaitProperties;

if (args.Length > 0 && args[0] == "--rollback")
{
    return TraceRunner.Run(args[1..], "wait rollback", RollbackTrace.Arbitrary, WaitRollback.CheckAsync,
        "Negative control commits the buffered event just before the failing continuation escapes.");
}

return TraceRunner.Run(args, "wait ownership", WaitTrace.Arbitrary, WaitOwnership.CheckAsync,
    "Negative control rewrites a previously consumed event ID before redelivery.");
