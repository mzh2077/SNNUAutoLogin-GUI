using SNNUAutoLogin.Services;
using Xunit;

namespace GuardTests;

public sealed class RecoveryJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snnu-history-" + Guid.NewGuid().ToString("N"));
    private string History => Path.Combine(_root, "recovery-history.json");

    [Fact]
    public void CooldownSurvivesRestartAndClockRollback()
    {
        var now = DateTimeOffset.UnixEpoch;
        var cooldown = TimeSpan.FromMinutes(5);
        Assert.True(new RecoveryJournal(History).TryClaimExternalRepair(now, cooldown));
        var restarted = new RecoveryJournal(History);
        Assert.False(restarted.TryClaimExternalRepair(now.AddMinutes(-1), cooldown));
        Assert.False(restarted.TryClaimExternalRepair(now.AddMinutes(4), cooldown));
        Assert.True(restarted.TryClaimExternalRepair(now.AddMinutes(5), cooldown));
        Assert.Equal(now.AddMinutes(5), new RecoveryJournal(History).Snapshot().LastExternalRepairAt!.Value);
    }

    [Fact]
    public void RecordsHealthAndBoundsTimeline()
    {
        var now = DateTimeOffset.UnixEpoch;
        var journal = new RecoveryJournal(History);
        journal.ObserveExternal(now, ExternalHealthState.Reachable);
        journal.ObserveExternal(now.AddMinutes(1), ExternalHealthState.Reachable);
        Assert.Equal(now, journal.Snapshot().LastHealthyAt!.Value);
        journal.ObserveExternal(now.AddMinutes(5), ExternalHealthState.Reachable);
        Assert.Equal(now.AddMinutes(5), journal.Snapshot().LastHealthyAt!.Value);
        for (int i = 0; i < 220; i++)
            journal.Record(now.AddMinutes(10 + i), RecoveryEventKind.AuthenticationAttempted, "开始认证恢复");
        var snapshot = new RecoveryJournal(History).Snapshot(500);
        Assert.True(snapshot.Persistent);
        Assert.True(snapshot.PersistenceHealthy);
        Assert.Equal(200, snapshot.Events.Count);
        Assert.Equal(now.AddMinutes(5), snapshot.LastHealthyAt!.Value);
    }

    [Fact]
    public void DamagedJournalDoesNotAllowAutomaticDisconnect()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(History, "invalid");
        var journal = new RecoveryJournal(History);
        Assert.False(journal.Snapshot().PersistenceHealthy);
        Assert.False(journal.TryClaimExternalRepair(DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5)));
        Assert.Equal("invalid", File.ReadAllText(History));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Events\":null,\"LastExternalRepairAt\":null,\"LastHealthyAt\":null}")]
    public void StructurallyInvalidJournalBlocksRepair(string json)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(History, json);
        var journal = new RecoveryJournal(History);
        Assert.False(journal.Snapshot().PersistenceHealthy);
        Assert.False(journal.TryClaimExternalRepair(DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5)));
        Assert.Equal(json, File.ReadAllText(History));
    }

    [Fact]
    public void UnwritableJournalDoesNotAllowAutomaticDisconnect()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(History, "block");
        var journal = new RecoveryJournal(Path.Combine(History, "nested.json"));
        Assert.False(journal.TryClaimExternalRepair(DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5)));
        Assert.Null(journal.Snapshot().LastExternalRepairAt);
        Assert.False(journal.Snapshot().PersistenceHealthy);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
