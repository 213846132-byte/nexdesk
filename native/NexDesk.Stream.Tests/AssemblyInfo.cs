using Xunit;

// Loopback UDP latency assertions run sequentially so benchmark numbers are stable and repeatable.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
