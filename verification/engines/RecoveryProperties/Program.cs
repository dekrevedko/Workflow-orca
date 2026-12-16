using OrcaCore.Verification;
using OrcaCore.Verification.RecoveryProperties;

if (args is ["--lean", var executable]) return await LeanReplay.RunAsync(executable);

return TraceRunner.Run(args, "durable recovery", RecoveryTrace.Arbitrary, DurableRecovery.CheckAsync,
    "Negative control omits retry timer delivery on the restarted runtime.");
