using OrcaCore.Verification;
using OrcaCore.Verification.RetentionProperties;

return TraceRunner.Run(args, "ephemeral retention", RetentionTrace.Arbitrary,
    (trace, control) => Task.FromResult(TerminalRetention.Check(trace, control)),
    "Negative control makes the sweep at the inclusive age boundary observe a one-tick-early clock.");
