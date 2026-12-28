using l99.driver.@base;
using Xunit;

namespace FanucStudio.Tests;

[CollectionDefinition("MachineStatusRegistry", DisableParallelization = true)]
public class MachineStatusRegistryCollectionDefinition;

[Collection("MachineStatusRegistry")]
public class MachineStatusRegistryTests : IDisposable
{
    public MachineStatusRegistryTests() => MachineStatusRegistry.Clear();

    public void Dispose() => MachineStatusRegistry.Clear();

    [Fact]
    public void Set_assigns_strictly_increasing_sequences_updates_snapshot_and_fires_event()
    {
        var received = new List<MachineStatusEntry>();
        void Handler(MachineStatusEntry entry) => received.Add(entry);
        MachineStatusRegistry.StatusChanged += Handler;

        try
        {
            var e1 = MachineStatusRegistry.Set("Mill-02", MachineLifecycleState.Initializing);
            var e2 = MachineStatusRegistry.Set("Mill-01", MachineLifecycleState.Offline, "connect", "FOCAS rc=-16");
            var e3 = MachineStatusRegistry.Set("Mill-02", MachineLifecycleState.Failed, "transport", "type not found");

            Assert.True(e1.Sequence < e2.Sequence);
            Assert.True(e2.Sequence < e3.Sequence);
            Assert.True(e1.TimestampMs > 0);
            Assert.True(e2.TimestampMs > 0);
            Assert.True(e3.TimestampMs > 0);

            Assert.Equal(new[] { e1, e2, e3 }, received);

            var snapshot = MachineStatusRegistry.Snapshot();
            Assert.Equal(2, snapshot.Count);

            // Snapshot is ordered by MachineId (Ordinal) and reflects latest state per machine
            Assert.Equal("Mill-01", snapshot[0].MachineId);
            Assert.Equal(MachineLifecycleState.Offline, snapshot[0].State);
            Assert.Equal("connect", snapshot[0].Stage);
            Assert.Equal("FOCAS rc=-16", snapshot[0].Error);
            Assert.Equal(e2.Sequence, snapshot[0].Sequence);

            Assert.Equal("Mill-02", snapshot[1].MachineId);
            Assert.Equal(MachineLifecycleState.Failed, snapshot[1].State);
            Assert.Equal("transport", snapshot[1].Stage);
            Assert.Equal("type not found", snapshot[1].Error);
            Assert.Equal(e3.Sequence, snapshot[1].Sequence);
        }
        finally
        {
            MachineStatusRegistry.StatusChanged -= Handler;
        }
    }

    [Fact]
    public void Clear_empties_snapshot_and_resets_sequence()
    {
        MachineStatusRegistry.Set("Mill-01", MachineLifecycleState.Ok);
        MachineStatusRegistry.Set("Mill-02", MachineLifecycleState.Offline);

        MachineStatusRegistry.Clear();

        Assert.Empty(MachineStatusRegistry.Snapshot());
        var next = MachineStatusRegistry.Set("Mill-03", MachineLifecycleState.Initializing);
        Assert.Equal(1, next.Sequence);
    }

    [Fact]
    public void Set_isolates_throwing_subscriber_and_notifies_remaining_listeners()
    {
        var received = new List<MachineStatusEntry>();
        void ThrowingHandler(MachineStatusEntry _) => throw new InvalidOperationException("listener boom");
        void RecordingHandler(MachineStatusEntry entry) => received.Add(entry);

        MachineStatusRegistry.StatusChanged += ThrowingHandler;
        MachineStatusRegistry.StatusChanged += RecordingHandler;

        try
        {
            var entry = MachineStatusRegistry.Set("Mill-01", MachineLifecycleState.Ok);
            Assert.Equal(entry, Assert.Single(MachineStatusRegistry.Snapshot()));
            Assert.Equal(entry, Assert.Single(received));
        }
        finally
        {
            MachineStatusRegistry.StatusChanged -= ThrowingHandler;
            MachineStatusRegistry.StatusChanged -= RecordingHandler;
        }
    }
}
