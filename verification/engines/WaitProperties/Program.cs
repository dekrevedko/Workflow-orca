using OrcaCore.Verification;
using OrcaCore.Verification.WaitProperties;

return TraceRunner.Run(args, "wait ownership", WaitTrace.Arbitrary, WaitOwnership.CheckAsync,
    "Negative control rewrites a previously consumed event ID before redelivery.");
