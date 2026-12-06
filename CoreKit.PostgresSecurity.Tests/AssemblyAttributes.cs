using Xunit;

// The runtime role (dastarkhwan_app) is cluster-level state on the test server, created by
// every scratch database's role script; running classes in parallel would race its
// creation and the per-class scratch databases serve no shared-nothing benefit.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
