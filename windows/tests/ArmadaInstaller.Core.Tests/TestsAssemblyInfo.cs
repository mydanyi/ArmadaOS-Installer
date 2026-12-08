using Xunit;

// The EDL device profile catalog is a process-global registry and the simulated rigs share
// deterministic fixture directories, so the suites run sequentially.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
