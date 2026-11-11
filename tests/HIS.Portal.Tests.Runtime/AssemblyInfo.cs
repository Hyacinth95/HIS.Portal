using Xunit;

// The S3 lab drives process-wide fixture switches and environment-derived journal/state paths.
// Running test classes in parallel would let one case's switch/journal directory affect another.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
