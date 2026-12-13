using OrcaCore.Verification;
using OrcaCore.Verification.RecoveryProperties;

return TraceRunner.Run(args, "durable recovery", RecoveryTrace.Arbitrary, DurableRecovery.CheckAsync,
    "Negative control omits retry timer delivery on the restarted runtime.");
