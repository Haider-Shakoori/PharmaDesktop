using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class BranchTransferAttemptCoordinatorTests
{
    [Theory]
    [InlineData(BranchTransferCommandKind.Request)]
    [InlineData(BranchTransferCommandKind.Approve)]
    [InlineData(BranchTransferCommandKind.Dispatch)]
    [InlineData(BranchTransferCommandKind.Receive)]
    public async Task Restart_after_lost_response_replays_the_exact_durable_command(BranchTransferCommandKind kind)
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        var supplied = new List<DesktopBranchTransferLine> { new("batch-1", 1.25m) };
        var command = kind switch
        {
            BranchTransferCommandKind.Request => new BranchTransferCommand(kind, null, "from", "to", "Example adjustment", supplied),
            BranchTransferCommandKind.Receive => new BranchTransferCommand(kind, "transfer-1", null, null, null, supplied),
            _ => new BranchTransferCommand(kind, "transfer-1", null, null, null, []),
        };

        using (var first = fixture.Open())
        {
            await first.PrepareAsync(id, fixture.Selection, command);
            Assert.Empty(fixture.Requests);
            fixture.LoseNext = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => first.SubmitAsync(id, fixture.Selection));
        }

        // The original UI input is no longer retained by the coordinator.
        supplied.Clear();
        using var restarted = fixture.Open();
        var pending = Assert.Single(await restarted.ListPendingAsync(fixture.Selection));
        Assert.Equal(id, pending.IntentId);
        if (kind is BranchTransferCommandKind.Request or BranchTransferCommandKind.Receive)
            Assert.Equal(new DesktopBranchTransferLine("batch-1", 1.25m), Assert.Single(pending.Command.Lines));

        var result = await restarted.SubmitAsync(id, fixture.Selection);
        var requests = fixture.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(requests[0], requests[1]);
        using var json = JsonDocument.Parse(requests[0].Body);
        Assert.Equal("desktop-" + id.ToString("N"), json.RootElement.GetProperty("action_key").GetString());
        Assert.Equal("transfer-1", result.Id);
        Assert.Empty(await restarted.ListPendingAsync(fixture.Selection));
        using var third = fixture.Open();
        Assert.Equal(result, await third.SubmitAsync(id, fixture.Selection));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("branch")]
    [InlineData("revision")]
    [InlineData("tenant")]
    [InlineData("user")]
    [InlineData("activation")]
    [InlineData("device")]
    public async Task Wrong_current_scope_does_not_send_or_rekey(string changed)
    {
        using var fixture = new Fixture();
        using var initial = fixture.Open();
        var id = Guid.NewGuid();
        var command = new BranchTransferCommand(BranchTransferCommandKind.Approve, "transfer-1", null, null, null, []);
        await initial.PrepareAsync(id, fixture.Selection, command);

        var changedSelection = fixture.SelectWith(changed);
        using var recovered = fixture.Open();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovered.SubmitAsync(id, changedSelection));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovered.PrepareAsync(id, changedSelection, command));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task Concurrent_preparations_and_retries_never_use_a_second_key_or_payload()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        var command = new BranchTransferCommand(BranchTransferCommandKind.Dispatch, "transfer-1", null, null, null, []);
        using var first = fixture.Open();
        using var second = fixture.Open();
        await Task.WhenAll(Task.Run(() => first.PrepareAsync(id, fixture.Selection, command)),
            Task.Run(() => second.PrepareAsync(id, fixture.Selection, command)));
        Assert.Single(await first.ListPendingAsync(fixture.Selection));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.PrepareAsync(id, fixture.Selection,
            command with { TransferId = "other-transfer" }));
        var results = await Task.WhenAll(Task.Run(() => first.SubmitAsync(id, fixture.Selection)),
            Task.Run(() => second.SubmitAsync(id, fixture.Selection)));
        Assert.All(results, result => Assert.Equal("transfer-1", result.Id));
        var request = Assert.Single(fixture.Requests.Distinct());
        Assert.Contains("desktop-" + id.ToString("N"), request.Body);
        Assert.Empty(await first.ListPendingAsync(fixture.Selection));
    }

    [Fact]
    public async Task Transport_boundary_blocks_replaced_activation_and_preserves_pending_command()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        using var coordinator = fixture.Open();
        var command = new BranchTransferCommand(BranchTransferCommandKind.Approve, "transfer-1", null, null, null, []);
        await coordinator.PrepareAsync(id, fixture.Selection, command);
        var prior = fixture.State;
        var loads = 0;
        fixture.AfterLoad = () =>
        {
            if (++loads != 2) return;
            fixture.AfterLoad = null;
            fixture.SelectWith("activation");
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => coordinator.SubmitAsync(id, fixture.Selection));
        Assert.Empty(fixture.Requests);
        fixture.State = prior;
        // A restart under the original signed identity can still recover.
        using var restarted = fixture.Open();
        Assert.Equal(id, Assert.Single(await restarted.ListPendingAsync(fixture.Selection)).IntentId);
    }

    [Fact]
    public async Task A_mismatched_confirmation_cannot_mark_the_original_transition_complete()
    {
        using var fixture = new Fixture();
        using var coordinator = fixture.Open();
        var id = Guid.NewGuid();
        var command = new BranchTransferCommand(BranchTransferCommandKind.Receive, "transfer-1", null, null, null,
            [new("line-1", 2m)]);
        await coordinator.PrepareAsync(id, fixture.Selection, command);
        fixture.ResultId = "wrong-transfer";
        await Assert.ThrowsAsync<CryptographicException>(() => coordinator.SubmitAsync(id, fixture.Selection));
        Assert.Equal(id, Assert.Single(await coordinator.ListPendingAsync(fixture.Selection)).IntentId);
    }

    [WindowsFact]
    public async Task Windows_current_user_store_roundtrips_intent_and_rejects_altered_ciphertext()
    {
        if (!OperatingSystem.IsWindows()) return; // Also informs the platform analyzer.
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        var marker = "Synthetic-DPAPI-note-" + Guid.NewGuid().ToString("N");
        var command = new BranchTransferCommand(BranchTransferCommandKind.Request, null, "from", "to", marker,
            [new("synthetic-batch", 1m)]);

        using (var first = fixture.OpenWithWindowsDpapi())
            await first.PrepareAsync(id, fixture.Selection, command);

        using (var reopened = fixture.OpenWithWindowsDpapi())
        {
            var pending = Assert.Single(await reopened.ListPendingAsync(fixture.Selection));
            Assert.Equal(id, pending.IntentId);
            Assert.Equal(marker, pending.Command.Notes);
        }

        var persisted = Assert.Single(Directory.EnumerateFiles(fixture.Root, "*.bin", SearchOption.AllDirectories));
        var envelope = await File.ReadAllBytesAsync(persisted);
        Assert.True(envelope.Length > 32);
        Assert.Equal(-1, envelope.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)));
        envelope[envelope.Length / 2] ^= 0x01;
        await File.WriteAllBytesAsync(persisted, envelope);

        using var rejected = fixture.OpenWithWindowsDpapi();
        await Assert.ThrowsAsync<CryptographicException>(() => rejected.ListPendingAsync(fixture.Selection));
        await Assert.ThrowsAsync<CryptographicException>(() => rejected.SubmitAsync(id, fixture.Selection));
        Assert.Empty(fixture.Requests);
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Exercises production Windows CurrentUser DPAPI.";
        }
    }

    private sealed class LicensingOnlyPaths(string root) : IApplicationPaths
    {
        public string LicensingDirectory => root;
        public string RootDirectory => root;
        public string ActivationStatePath => throw new NotSupportedException();
        public string BackupsDirectory => throw new NotSupportedException();
        public string CertificatesDirectory => throw new NotSupportedException();
        public string ConfigDirectory => throw new NotSupportedException();
        public string DatabasePath => throw new NotSupportedException();
        public string InstallationIdPath => throw new NotSupportedException();
        public string LogsDirectory => throw new NotSupportedException();
        public string NetworkConfigurationPath => throw new NotSupportedException();
        public string NetworkLogPath => throw new NotSupportedException();
        public string NetworkSecretsPath => throw new NotSupportedException();
        public string ServerCertificatePath => throw new NotSupportedException();
        public string UpdatesDirectory => throw new NotSupportedException();
        public string UserSessionStatePath => throw new NotSupportedException();
        public void EnsureCreated() => Directory.CreateDirectory(root);
    }

    private sealed class Fixture : IDisposable, IUserSessionStore, ISignedDesktopSessionVerifier
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "DarmaltoonTransferTest-" + Guid.NewGuid().ToString("N"));
        private readonly byte[] _fixtureKey = RandomNumberGenerator.GetBytes(32);
        public readonly ConcurrentQueue<SyntheticRequest> Requests = new();
        public string Root => _root;
        public DesktopSessionState State { get; set; }
        public DesktopBranchSelection Selection { get; }
        public Action? AfterLoad { get; set; }
        public bool LoseNext { get; set; }
        public string ResultId { get; set; } = "transfer-1";

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            var now = DateTimeOffset.UtcNow;
            var user = new UserSessionSnapshot("user-a", "tenant-a", "activation-a", "device-a",
                "Synthetic", "synthetic@example.test", new HashSet<string>(), new HashSet<string>(), now, now.AddMinutes(20));
            State = new DesktopSessionState("synthetic-bearer", user, now, now, null);
            Selection = Select("branch-a", new string('a', 64));
        }

        public BranchTransferAttemptCoordinator Open() => new(
            new BranchTransferAttemptStore(_root, id => new FixtureCodec(_fixtureKey, id)), this, this,
            new FixtureHandler(this));

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public BranchTransferAttemptCoordinator OpenWithWindowsDpapi() => new(
            new BranchTransferAttemptStore(new LicensingOnlyPaths(_root)), this, this, new FixtureHandler(this));

        public DesktopBranchSelection SelectWith(string changed)
        {
            var user = State.User;
            user = changed switch
            {
                "tenant" => user with { TenantId = "tenant-b" },
                "user" => user with { UserId = "user-b" },
                "activation" => user with { ActivationId = "activation-b" },
                "device" => user with { DeviceId = "device-b" },
                _ => user,
            };
            if (user != State.User) State = State with { User = user };
            return Select(changed == "branch" ? "branch-b" : "branch-a", new string(changed == "revision" ? 'b' : 'a', 64));
        }

        private DesktopBranchSelection Select(string branch, string revision)
        {
            var selected = new DesktopBranchSelection(AuthenticatedBranchCatalogFixture.Bind(new DesktopBranchCatalog(State.User.TenantId, State.User.UserId, revision,
                [new("branch-a", "A", "Main"), new("branch-b", "B", "Second")], [new("from", "branch-a"), new("to", "branch-b")]), State));
            selected.Select(branch);
            return selected;
        }

        public Task<DesktopSessionState?> LoadAsync(CancellationToken cancellationToken = default)
        {
            var state = State;
            AfterLoad?.Invoke();
            return Task.FromResult<DesktopSessionState?>(state);
        }

        public Task SaveAsync(DesktopSessionState state, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public UserSessionSnapshot Verify(string token) => token == State.AccessToken ? State.User : throw new CryptographicException();

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_fixtureKey);
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed record SyntheticRequest(string Route, string Revision, string Body);

    private sealed class FixtureHandler(Fixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            fixture.Requests.Enqueue(new SyntheticRequest(request.RequestUri!.AbsolutePath,
                Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")), body));
            if (fixture.LoseNext)
            {
                fixture.LoseNext = false;
                throw new HttpRequestException("Synthetic lost response after acceptance");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new { data = new { id = fixture.ResultId, status = "received" } }),
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class FixtureCodec(byte[] key, Guid id) : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            using var aes = new AesGcm(key, tagSizeInBytes: 16);
            var result = new byte[12 + 16 + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            aes.Encrypt(result.AsSpan(0, 12), plaintext, result.AsSpan(28), result.AsSpan(12, 16), id.ToByteArray());
            return result;
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope)
        {
            using var aes = new AesGcm(key, tagSizeInBytes: 16);
            var result = new byte[envelope.Length - 28];
            aes.Decrypt(envelope[..12], envelope[28..], envelope.Slice(12, 16), result, id.ToByteArray());
            return result;
        }
    }
}
