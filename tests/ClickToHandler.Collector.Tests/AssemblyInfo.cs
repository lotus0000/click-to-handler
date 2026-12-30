// One test class runs a real ClickToHandler.AspNetCore app in-process; its ActivityListener is process-wide.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
