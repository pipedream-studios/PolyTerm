using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// Drives <see cref="BitwardenApiClient"/> against a real local HTTP server (a hand-rolled fake
/// Vaultwarden identity/sync API, not a mock), matching this repo's general testing convention (see
/// issue #73's own real-<c>HttpListener</c>-backed diagnostic tests) — verifies prelogin/login/
/// 2FA-retry/sync request construction and response parsing without needing a live Bitwarden/
/// Vaultwarden server. The one thing this can't substitute for: whether the real wire format assumed
/// here (verified against Vaultwarden's own source — see the plan this was built from) actually
/// matches a real server. That needs a real end-to-end test against an actual vault.
/// </summary>
public sealed class BitwardenApiClientTests
{
    private const string Email = "test@example.com";
    private const string MasterPassword = "correct horse battery staple";

    [Fact]
    public async Task LoginAsync_Success_DecryptsTheUserKey_AndUnlocksTheSession()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated);

        var result = await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);

        // Prove the full chain actually worked: decrypt a field with the resulting user key and
        // confirm it matches what was encrypted with the *expected* key computed independently above.
        var field = EncryptForTest("hunter2", userKey);
        client.DecryptWithUserKey(field).Should().Be("hunter2");
    }

    [Fact]
    public async Task LoginAsync_Argon2idAccount_UnlocksAndDecrypts_UsingSdkReferenceVector()
    {
        // Master key from bitwarden/sdk-internal crates/bitwarden-crypto/src/keys/kdf.rs
        // (test_master_key_derive_argon2) — hardcoded here so the test does not rely on
        // BitwardenCrypto.DeriveMasterKey to produce the server's expected hash/key (issue #793).
        byte[] sdkMasterKey =
        [
            207, 240, 225, 177, 162, 19, 163, 76, 98, 106, 179, 175, 224, 9, 17, 240,
            20, 147, 237, 47, 246, 150, 141, 184, 62, 225, 131, 242, 51, 53, 225, 242,
        ];
        const string password = "67t9b5g67$%Dh89n";
        const string email = "test_key";
        var userKey = RandomNumberGenerator.GetBytes(64);
        var keyEncString = EncryptForTest(userKey, BitwardenCrypto.StretchKey(sdkMasterKey));

        using var server = new FakeVaultwardenServer
        {
            PreloginResponseBody = """{"kdf":1,"kdfIterations":4,"kdfMemory":32,"kdfParallelism":2}""",
            MasterPasswordHash = BitwardenCrypto.ComputeMasterPasswordHash(sdkMasterKey, password),
            TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""",
        };

        using var client = MakeClient(server.BaseUrl);
        var result = await client.LoginAsync(email, password, null, TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        client.DecryptWithUserKey(EncryptForTest("argon2-secret", userKey)).Should().Be("argon2-secret");
    }

    [Fact]
    public async Task LoginAsync_TwoFactorRequired_ThenSucceedsOnRetryWithCode()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        server.RequireTwoFactor = true;

        using var client = MakeClient(server.BaseUrl);

        var first = await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken);
        first.Success.Should().BeFalse();
        first.TwoFactorRequired.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated, "a 2FA challenge alone must not count as logged in");

        var second = await client.LoginAsync(Email, MasterPassword, "123456", TestContext.Current.CancellationToken);
        second.Success.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
    }

    /// <summary>
    /// The server chooses how hard the password hash is to reverse, before it gets that hash (issue #770). Even a token
    /// answer that would log in must not be reached.
    /// </summary>
    [Theory]
    [InlineData("""{"kdf":0,"kdfIterations":1}""", "PBKDF2 iterations")]
    [InlineData("""{"kdf":0,"kdfIterations":4999}""", "PBKDF2 iterations")]
    [InlineData("""{"kdf":0,"kdfIterations":2147483647}""", "PBKDF2 iterations")]
    [InlineData("""{"kdf":0,"kdfIterations":-5000}""", "PBKDF2 iterations")]
    [InlineData("""{"kdf":1,"kdfIterations":1,"kdfMemory":64,"kdfParallelism":4}""", "Argon2 iterations")]
    [InlineData("""{"kdf":1,"kdfIterations":1000000,"kdfMemory":64,"kdfParallelism":4}""", "Argon2 iterations")]
    [InlineData("""{"kdf":1,"kdfIterations":3,"kdfMemory":1,"kdfParallelism":4}""", "Argon2 memory")]
    [InlineData("""{"kdf":1,"kdfIterations":3,"kdfMemory":2000000,"kdfParallelism":4}""", "Argon2 memory")]
    [InlineData("""{"kdf":1,"kdfIterations":3,"kdfParallelism":4}""", "Argon2 memory")]
    [InlineData("""{"kdf":1,"kdfIterations":3,"kdfMemory":64,"kdfParallelism":0}""", "Argon2 parallelism")]
    [InlineData("""{"kdf":7,"kdfIterations":600000}""", "type 7")]
    [InlineData("{}", "no usable")]
    [InlineData("[]", "no usable")]
    [InlineData("""{"kdf":"0","kdfIterations":600000}""", "no usable")]
    [InlineData("""{"kdf":0,"kdfIterations":99999999999}""", "no usable")]
    public async Task LoginAsync_KdfSettingsThatAreNotSafe_AreRefused(string prelogin, string reason)
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer { PreloginResponseBody = prelogin };
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        var result = await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain(reason);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated);
    }

    [Theory]
    [InlineData(0, 5000, null, null)]
    [InlineData(0, 2_000_000, null, null)]
    [InlineData(1, 2, 16, 1)]
    [InlineData(1, 10, 1024, 16)]
    public void KdfSettings_WithinBitwardensOwnLimits_AreAccepted(int type, int iterations, int? memory, int? parallelism) =>
        new BitwardenKdfConfig(type, iterations, memory, parallelism).WhyRefused().Should().BeNull();

    [Fact]
    public async Task LoginAsync_WrongPassword_ReportsFailure_NotTwoFactorRequired()
    {
        using var server = new FakeVaultwardenServer();
        server.TokenStatusCode = (int)HttpStatusCode.BadRequest;
        server.TokenResponseBody = """{"error":"invalid_grant","error_description":"Username or password is incorrect. Try again"}""";

        using var client = MakeClient(server.BaseUrl);
        var result = await client.LoginAsync(Email, "wrong password", null, TestContext.Current.CancellationToken);

        result.Success.Should().BeFalse();
        result.TwoFactorRequired.Should().BeFalse();
        result.ErrorMessage.Should().Contain("incorrect");
    }

    /// <summary>
    /// Issue #509: a wrong master password showed an empty error line, because Vaultwarden sends
    /// <c>"error_description": ""</c> and puts the text in <c>message</c> / <c>errorModel.message</c>.
    /// </summary>
    [Theory]
    [InlineData( // Vaultwarden's ApiErrorResponse, as serialised by its src/error.rs
        """{"message":"Username or password is incorrect. Try again","validationErrors":{"":["Username or password is incorrect. Try again"]},"errorModel":{"message":"Username or password is incorrect. Try again","object":"error"},"error":"","error_description":"","exceptionMessage":null,"exceptionStackTrace":null,"innerExceptionMessage":null,"object":"error"}""",
        "Username or password is incorrect. Try again")]
    [InlineData( // Bitwarden's own server: a code in error_description, the text in ErrorModel.Message
        """{"error":"invalid_grant","error_description":"invalid_username_or_password","ErrorModel":{"Message":"Username or password is incorrect. Try again.","Object":"error"}}""",
        "Username or password is incorrect. Try again.")]
    [InlineData("""{"message":"Too many login attempts."}""", "Too many login attempts.")]
    [InlineData("""{"error":"","error_description":"","message":"  ","errorModel":{"message":""}}""", "Login failed.")]
    [InlineData("""{"error":"invalid_grant","error_description":42}""", "Login failed.")]
    [InlineData("""["not","an","object"]""", "Login failed with an unrecognized error response.")]
    [InlineData("<html>Bad Gateway</html>", "Login failed with an unrecognized error response.")]
    public async Task LoginAsync_Failure_ShowsTheServersReason_NeverAnEmptyOne(string body, string expected)
    {
        using var server = new FakeVaultwardenServer();
        server.TokenStatusCode = (int)HttpStatusCode.BadRequest;
        server.TokenResponseBody = body;

        using var client = MakeClient(server.BaseUrl);
        var result = await client.LoginAsync(Email, "wrong password", null, TestContext.Current.CancellationToken);

        result.Success.Should().BeFalse();
        result.TwoFactorRequired.Should().BeFalse();
        result.ErrorMessage.Should().Be(expected);
    }

    [Fact]
    public async Task UnlockAsync_WithoutAPriorLogin_FailsWithAClearMessage()
    {
        using var server = new FakeVaultwardenServer();
        using var client = MakeClient(server.BaseUrl);

        var result = await client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("email");
    }

    [Fact]
    public async Task UnlockAsync_AfterAnEarlierLogin_ReAuthenticatesWithTheCachedEmail()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        client.LogOut();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated, "LogOut forgets the cached email too, not just the key");

        // Re-login (simulating a fresh app session that still remembers the email some other way isn't
        // supported - LogOut is a full reset). Confirm a *successful* login puts us back in Locked-then-
        // Unlocked territory by checking UnlockAsync only works when an email is actually cached.
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var unlockResult = await client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken);

        unlockResult.Success.Should().BeTrue("UnlockAsync should re-run login using the email cached from the earlier successful LoginAsync call");
        _ = userKey; // already exercised by the full-chain assertion in the first test
    }

    [Fact]
    public async Task Lock_KeepsTheAccount_SoUnlockNeedsOnlyTheMasterPassword()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        client.Lock();

        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        client.AccountEmail.Should().Be(Email);
        (await client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
    }

    /// <summary>A connect can offer Unlock or Log In from what resolving says (issue #490); the message is the one MCP and the CLI show.</summary>
    [Fact]
    public async Task Resolve_SaysWhetherTheVaultIsLockedOrLoggedOut()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        using var client = MakeClient(server.BaseUrl);
        var provider = MakeProvider(client);
        var reference = new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" };

        var loggedOut = await provider.Invoking(p => p.ResolveAsync(reference, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();
        loggedOut.Which.Problem.Should().Be(VaultProblem.LoggedOut);
        loggedOut.Which.Message.Should().Be("Bitwarden vault is not unlocked.");

        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        client.Lock();

        (await provider.Invoking(p => p.ResolveAsync(reference, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>()).Which.Problem.Should().Be(VaultProblem.Locked);
    }

    [Fact]
    public async Task StatusChanged_IsRaisedOncePerChange_ByLogin_Lock_Unlock_AndLogOut()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        using var client = MakeClient(server.BaseUrl);
        var seen = new List<BitwardenAuthStatus>();
        client.StatusChanged += (_, _) => seen.Add(client.CheckStatus());

        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        client.Lock();
        client.Lock();
        (await client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        client.LogOut();

        seen.Should().Equal(
            [BitwardenAuthStatus.Unlocked, BitwardenAuthStatus.Locked, BitwardenAuthStatus.Unlocked, BitwardenAuthStatus.Unauthenticated],
            "logging in again while unlocked, or locking twice, changes nothing");
    }

    [Fact]
    public async Task StatusChanged_IsNotRaised_ByAFailedLogin()
    {
        using var server = new FakeVaultwardenServer();
        server.TokenStatusCode = (int)HttpStatusCode.BadRequest;
        server.TokenResponseBody = """{"error":"invalid_grant","error_description":"Username or password is incorrect. Try again"}""";
        using var client = MakeClient(server.BaseUrl);
        var raised = 0;
        client.StatusChanged += (_, _) => raised++;

        (await client.LoginAsync(Email, "wrong password", null, TestContext.Current.CancellationToken)).Success.Should().BeFalse();

        raised.Should().Be(0);
    }

    [Fact]
    public async Task SyncAsync_DecryptsCipherFields_ForPersonalItems()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var encryptedName = EncryptForTest("My Server", userKey);
        var encryptedUsername = EncryptForTest("root", userKey);
        var encryptedPassword = EncryptForTest("s3cr3t", userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "cipher-1", "type": 1, "name": "{{encryptedName}}",
                  "login": { "username": "{{encryptedUsername}}", "password": "{{encryptedPassword}}" } },
                { "id": "cipher-2", "type": 2, "name": "{{encryptedName}}" }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var sync = await client.SyncAsync(TestContext.Current.CancellationToken);

        sync.Ciphers.Should().HaveCount(2);
        var login = sync.Ciphers.Single(c => c.Id == "cipher-1");
        client.DecryptWithUserKey(login.Name!).Should().Be("My Server");
        client.DecryptWithUserKey(login.Username!).Should().Be("root");
        client.DecryptWithUserKey(login.Password!).Should().Be("s3cr3t");
    }

    /// <summary>
    /// The existing "for personal items" test's non-Login cipher (type 2) simply omits the "login" key
    /// entirely, which TryGetProperty already handles fine (property not found, no crash) - it never
    /// exercised the real bug. Bitwarden's actual /api/sync response instead includes "login" with an
    /// explicit JSON null value for every non-Login cipher type (secure notes, cards, identities), which
    /// previously threw InvalidOperationException ("requires an element of type 'Object', but the
    /// target element has type 'Null'") from inside SyncAsync, before BitwardenProvider.BrowseAsync's
    /// own type filter ever got a chance to skip it - crashing the credential picker for any real vault
    /// containing anything other than a plain Login item.
    /// </summary>
    [Fact]
    public async Task SyncAsync_WithANonLoginCipherWhoseLoginFieldIsExplicitJsonNull_DoesNotThrow()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = """
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "secure-note-1", "type": 2, "name": null, "login": null }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var act = async () => await client.SyncAsync();

        await act.Should().NotThrowAsync();
        var sync = await client.SyncAsync(TestContext.Current.CancellationToken);
        sync.Ciphers.Should().ContainSingle(c => c.Id == "secure-note-1");
    }

    /// <summary>
    /// Real, live coverage of login persistence (TryAutoUnlockAsync/RememberThisDeviceAsync/
    /// ForgetDeviceAsync) against the real OS keychain (Windows Credential Manager or the macOS login
    /// keychain), not a mock - matching this session's own
    /// LinuxUsbComPortDetectorTests/BundledX11ServerTests precedent for exercising a real OS integration
    /// rather than faking the seam away. Skips where <see cref="OsKeychainProviderTests"/> does, for the
    /// same reasons: on Linux, and on macOS under CI.
    /// </summary>
    private const string PersistenceSkipReason = "exercises the real OS keychain - only run on Windows, and on macOS outside CI.";

    [Fact]
    public async Task RememberThisDeviceAsync_ThenTryAutoUnlockAsync_OnAFreshClient_RestoresAnUnlockedSession()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (userKey, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            // A SECOND, independent BitwardenApiClient instance - proves this is a real keychain
            // round-trip restoring a brand-new object's state, not just reading back the same instance.
            using var freshClient = MakeClient(server.BaseUrl);
            var raised = 0;
            freshClient.StatusChanged += (_, _) => raised++;
            var restored = await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken);

            restored.Should().Be(BitwardenAutoUnlockResult.Unlocked);
            freshClient.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
            raised.Should().Be(1, "the status bar's vault item follows the automatic unlock at start-up (issue #487)");
            var field = EncryptForTest("hunter2", userKey);
            freshClient.DecryptWithUserKey(field).Should().Be("hunter2",
                "the restored user key should be able to decrypt a field the same way the original login's key could");
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TryAutoUnlockAsync_WhenTheRefreshTokenIsRotated_RePersistsTheNewOne()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"original-refresh-token","Key":"{{keyEncString}}"}""";
        server.RefreshResponseBody = """{"access_token":"refreshed-access-token","refresh_token":"rotated-refresh-token"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            using var freshClient = MakeClient(server.BaseUrl);
            (await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken)).Should().Be(BitwardenAutoUnlockResult.Unlocked);

            var target =$"PolyTerm/Bitwarden/{server.BaseUrl.TrimEnd('/')}/{email.Trim().ToLowerInvariant()}";
            var keychain = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
            using var stored = await keychain.ResolveAsync(
                new CredentialReference(OsKeychainProvider.Id, $"{target}|{email}"), TestContext.Current.CancellationToken);
            Encoding.UTF8.GetString(stored.Secret!).Should().Contain("rotated-refresh-token",
                "TryAutoUnlockAsync should re-persist a rotated refresh token, not leave the stale original one in the keychain");
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Issue #488: a refused login and a server error get different notices, so they're told apart.</summary>
    [Theory]
    [InlineData(400, BitwardenAutoUnlockResult.Refused)]
    [InlineData(401, BitwardenAutoUnlockResult.Refused)]
    [InlineData(500, BitwardenAutoUnlockResult.ServerUnavailable)]
    [InlineData(503, BitwardenAutoUnlockResult.ServerUnavailable)]
    public async Task TryAutoUnlockAsync_WhenTheRefreshGrantFails_SaysWhy_WithoutThrowing(int statusCode, BitwardenAutoUnlockResult expected)
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            server.RefreshStatusCode = statusCode;
            server.RefreshResponseBody = """{"error":"invalid_grant"}""";

            using var freshClient = MakeClient(server.BaseUrl);
            var restored = await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken);

            restored.Should().Be(expected, "a failed refresh should fail gracefully, not throw");
            freshClient.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated);
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TryAutoUnlockAsync_WhenTheServerIsGone_SaysItIsUnavailable()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();
            server.Dispose();

            using var freshClient = MakeClient(server.BaseUrl);
            (await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken))
                .Should().Be(BitwardenAutoUnlockResult.ServerUnavailable);
            freshClient.CheckStatus().Should().Be(BitwardenAuthStatus.Unauthenticated);
        }
        finally
        {
            server.Dispose();
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TryAutoUnlockAsync_WhenTheRememberedEntryIsCorrupt_SaysItIsUnreadable_WithoutAskingTheServer()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        using var server = new FakeVaultwardenServer();
        using var client = MakeClient(server.BaseUrl);
        var target = $"PolyTerm/Bitwarden/{server.BaseUrl.TrimEnd('/')}/{email.Trim().ToLowerInvariant()}";
        var keychain = new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance);
        await keychain.WriteAsync(target, email, "not json", TestContext.Current.CancellationToken);
        try
        {
            (await client.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken))
                .Should().Be(BitwardenAutoUnlockResult.Unreadable);
            server.RefreshRequested.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TryAutoUnlockAsync_WithNoRememberedDevice_HasNothingToTry_WithoutThrowing()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        using var server = new FakeVaultwardenServer();
        using var client = MakeClient(server.BaseUrl);

        var restored = await client.TryAutoUnlockAsync(UniqueEmail(), TestContext.Current.CancellationToken);

        restored.Should().Be(BitwardenAutoUnlockResult.NothingToTry);
    }

    [Fact]
    public async Task ForgetDeviceAsync_ThenTryAutoUnlockAsync_HasNothingToTry()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

        await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);

        using var freshClient = MakeClient(server.BaseUrl);
        (await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken))
            .Should().Be(BitwardenAutoUnlockResult.NothingToTry, "the device was just forgotten - nothing should be left to restore");
    }

    /// <summary>Issue #553: the login dialog ticks "Remember this device" from this, and unticking it forgets the device.</summary>
    [Fact]
    public async Task IsDeviceRememberedAsync_FollowsRememberThisDevice_AndTryForgetDevice()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.IsDeviceRememberedAsync(email, TestContext.Current.CancellationToken)).Should().BeFalse();

            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();
            (await client.IsDeviceRememberedAsync(email, TestContext.Current.CancellationToken)).Should().BeTrue();

            client.Lock();
            (await client.IsDeviceRememberedAsync(email, TestContext.Current.CancellationToken))
                .Should().BeTrue("locking leaves a remembered device alone, so the unlock dialog can show it");

            (await client.TryForgetDeviceAsync(email, TestContext.Current.CancellationToken)).Should().BeTrue();
            (await client.IsDeviceRememberedAsync(email, TestContext.Current.CancellationToken)).Should().BeFalse();
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Issue #384: only the user key and refresh token are remembered, so organization items used to be missing after auto-unlock.</summary>
    [Fact]
    public async Task TryAutoUnlockAsync_ThenBrowseAndResolve_IncludesOrganizationItems()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (userKey, keyEncString) = BuildUserKeyEncString(email);
        var org = OrganizationVault.Create(userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{org.EncryptedPrivateKey}}"}""";
        server.SyncResponseBody = org.SyncBody($$""" "privateKey": "{{org.EncryptedPrivateKey}}", """);

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            using var freshClient = MakeClient(server.BaseUrl);
            (await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken)).Should().Be(BitwardenAutoUnlockResult.Unlocked);

            await AssertOrganizationItemWorksAsync(MakeProvider(freshClient));
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Issue #384, without the keychain so it runs everywhere: with no <c>PrivateKey</c> from the token response, as
    /// after auto-unlock, the one in the sync profile is used - under either of the names a server sends it as.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrganizationItems_UseThePrivateKeyFromTheSyncProfile(bool underAccountKeys)
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var org = OrganizationVault.Create(userKey);
        var profileKey = underAccountKeys
            ? $$""" "privateKey": null, "accountKeys": { "publicKeyEncryptionKeyPair": { "wrappedPrivateKey": "{{org.EncryptedPrivateKey}}" } }, """
            : $$""" "privateKey": "{{org.EncryptedPrivateKey}}", "accountKeys": null, """;

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = org.SyncBody(profileKey);

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        await AssertOrganizationItemWorksAsync(MakeProvider(client));
    }

    /// <summary>Issue #384: if the key can't be restored, the user is told, and told how to log in again.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(""" "privateKey": "not-an-encstring", """)]
    [InlineData(""" "privateKey": "7.unsupported", """)]
    public async Task OrganizationItems_WithNoUsablePrivateKey_AreReported_UntilALoginSuppliesOne(string profileKey)
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var org = OrganizationVault.Create(userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = org.SyncBody(profileKey);

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().ContainSingle("the personal item still works").Which.ItemRef.Should().Be("personal");
        provider.BrowseNotice.Should().StartWith("1 organization item isn't shown").And.Contain("Log In / Unlock");
        var resolve = () => provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "shared" });
        await resolve.Should().ThrowAsync<InvalidOperationException>().WithMessage("*organization whose key isn't available*Log In / Unlock*");

        // Logging in again while still unlocked replaces the session.
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{org.EncryptedPrivateKey}}"}""";
        (await client.UnlockAsync(MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        await AssertOrganizationItemWorksAsync(provider);
    }

    /// <summary>One personal item and one organization item, plus the keys that go with them.</summary>
    private sealed record OrganizationVault(string EncryptedPrivateKey, string WrappedOrgKey, string PersonalName, string SharedName, string SharedPassword)
    {
        public static OrganizationVault Create(byte[] userKey)
        {
            using var rsa = RSA.Create(2048);
            var orgKey = RandomNumberGenerator.GetBytes(64);
            return new OrganizationVault(
                EncryptForTest(rsa.ExportPkcs8PrivateKey(), userKey),
                "4." + Convert.ToBase64String(rsa.Encrypt(orgKey, RSAEncryptionPadding.OaepSHA1)),
                EncryptForTest("Personal", userKey),
                EncryptForTest("Shared", orgKey),
                EncryptForTest("shared-pw", orgKey));
        }

        /// <param name="profileKey">JSON properties to put in the profile ahead of <c>organizations</c>, ending in a comma, or empty.</param>
        public string SyncBody(string profileKey) => $$"""
            {
              "profile": { {{profileKey}} "organizations": [ { "id": "org-1", "key": "{{WrappedOrgKey}}" } ] },
              "ciphers": [
                { "id": "personal", "type": 1, "name": "{{PersonalName}}" },
                { "id": "shared", "type": 1, "organizationId": "org-1", "name": "{{SharedName}}",
                  "login": { "username": null, "password": "{{SharedPassword}}" } }
              ]
            }
            """;
    }

    private static async Task AssertOrganizationItemWorksAsync(BitwardenProvider provider)
    {
        // Resolve first: a saved connection resolves its credential without ever browsing.
        using var resolved = await provider.ResolveAsync(
            new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "shared" }, TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(resolved.Secret!).Should().Be("shared-pw");

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);
        items.Select(i => i.DisplayName).Should().BeEquivalentTo(["Personal", "Shared"]);
        provider.BrowseNotice.Should().BeNull();
    }

    /// <summary>
    /// Issue #379: auto-unlock can wait a long time at startup (behind a macOS keychain prompt, or on a slow
    /// server). A password login made meanwhile must survive it.
    /// </summary>
    [Fact]
    public async Task TryAutoUnlockAsync_WhenAPasswordLoginFinishesWhileItIsWaiting_KeepsThatSession()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (userKey, keyEncString) = BuildUserKeyEncString(email);
        using var rsa = RSA.Create(2048);
        var orgKey = RandomNumberGenerator.GetBytes(64);
        var wrappedOrgKey = "4." + Convert.ToBase64String(rsa.Encrypt(orgKey, RSAEncryptionPadding.OaepSHA1));
        var privateKey = EncryptForTest(rsa.ExportPkcs8PrivateKey(), userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{privateKey}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [ { "id": "org-1", "key": "{{wrappedOrgKey}}" } ] },
              "ciphers": [
                { "id": "shared", "type": 1, "organizationId": "org-1", "name": "{{EncryptForTest("Shared", orgKey)}}" }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.HoldRefreshUntil = releaseRefresh.Task;

            using var freshClient = MakeClient(server.BaseUrl);
            var autoUnlock = freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken);
            await server.RefreshRequested.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            (await freshClient.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            releaseRefresh.SetResult();

            (await autoUnlock).Should().Be(BitwardenAutoUnlockResult.AlreadyUnlocked,
                "the vault was already unlocked by the time auto-unlock could finish");
            var items = await MakeProvider(freshClient).BrowseAsync(TestContext.Current.CancellationToken);
            items.Should().ContainSingle("the password login's organization key should still be there")
                .Which.DisplayName.Should().Be("Shared"); // this sync has no privateKey, so the key is the login's
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TryAutoUnlockAsync_WhenTheVaultIsAlreadyUnlocked_DoesNotUseTheRememberedRefreshToken()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            (await client.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken)).Should().Be(BitwardenAutoUnlockResult.AlreadyUnlocked);

            server.RefreshRequested.IsCompleted.Should().BeFalse("a rotated token would otherwise be spent for nothing");
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Issue #367: a missing <c>secret-tool</c> used to throw a <c>Win32Exception</c> that these methods didn't catch.</summary>
    [Fact]
    public async Task LoginPersistence_WhenSecretToolIsMissing_FailsWithoutCrashingTheCaller()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "OsKeychainProvider only uses secret-tool on Linux.");

        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"fake-access-token","refresh_token":"fake-refresh-token","Key":"{{keyEncString}}"}""";
        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        LinuxSecretService.ExecutableOverride.Value = $"polyterm-no-such-tool-{Guid.NewGuid():N}";

        (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
        (await client.TryAutoUnlockAsync(Email, TestContext.Current.CancellationToken)).Should().Be(BitwardenAutoUnlockResult.NothingToTry);
        var forget = () => client.ForgetDeviceAsync(Email, TestContext.Current.CancellationToken);
        await forget.Should().ThrowAsync<InvalidOperationException>("it can't tell whether an entry is still stored");
    }

    // ---- BitwardenProvider over a real sync payload: per-item (cipher) keys, issue #200 ----

    [Fact]
    public async Task BrowseAsync_PersonalItems_DecryptsBothLegacyItemsAndItemsWithTheirOwnKey()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var itemKey = RandomNumberGenerator.GetBytes(64);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "legacy", "type": 1, "key": null, "name": "{{EncryptForTest("Legacy Server", userKey)}}",
                  "login": { "username": "{{EncryptForTest("root", userKey)}}", "password": "{{EncryptForTest("old-pw", userKey)}}" } },
                { "id": "keyed", "type": 1, "key": "{{EncryptForTest(itemKey, userKey)}}", "name": "{{EncryptForTest("Keyed Server", itemKey)}}",
                  "login": { "username": "{{EncryptForTest("admin", itemKey)}}", "password": "{{EncryptForTest("new-pw", itemKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "legacy", DisplayName = "Legacy Server", Username = "root" },
            new { ItemRef = "keyed", DisplayName = "Keyed Server", Username = "admin" },
        });
        var resolved = await provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "keyed" }, TestContext.Current.CancellationToken);
        resolved.Username.Should().Be("admin");
        Encoding.UTF8.GetString(resolved.Secret!).Should().Be("new-pw");
    }

    /// <summary>The shape of the crash in issue #200: an organization item whose fields are encrypted with its own key, which in turn is encrypted with the org key.</summary>
    [Fact]
    public async Task BrowseAsync_OrganizationItems_DecryptsBothLegacyItemsAndItemsWithTheirOwnKey()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var rsa = RSA.Create(2048);
        var orgKey = RandomNumberGenerator.GetBytes(64);
        var wrappedOrgKey = "4." + Convert.ToBase64String(rsa.Encrypt(orgKey, RSAEncryptionPadding.OaepSHA1));
        var privateKey = EncryptForTest(rsa.ExportPkcs8PrivateKey(), userKey);
        var itemKey = RandomNumberGenerator.GetBytes(64);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{privateKey}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [ { "id": "org-1", "key": "{{wrappedOrgKey}}" } ] },
              "ciphers": [
                { "id": "legacy", "type": 1, "organizationId": "org-1", "name": "{{EncryptForTest("Legacy Shared", orgKey)}}",
                  "login": { "username": "{{EncryptForTest("root", orgKey)}}", "password": "{{EncryptForTest("old-pw", orgKey)}}" } },
                { "id": "keyed", "type": 1, "organizationId": "org-1", "key": "{{EncryptForTest(itemKey, orgKey)}}",
                  "name": "{{EncryptForTest("Keyed Shared", itemKey)}}",
                  "login": { "username": "{{EncryptForTest("admin", itemKey)}}", "password": "{{EncryptForTest("new-pw", itemKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "legacy", DisplayName = "Legacy Shared", Username = "root" },
            new { ItemRef = "keyed", DisplayName = "Keyed Shared", Username = "admin" },
        });
        var resolved = await provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "keyed" }, TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(resolved.Secret!).Should().Be("new-pw");
    }

    [Fact]
    public async Task BrowseAsync_SkipsAnItemThatFailsToDecrypt_AndStillListsTheRest()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var wrongKey = RandomNumberGenerator.GetBytes(64);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "corrupt", "type": 1, "name": "{{EncryptForTest("Unreadable", wrongKey)}}",
                  "login": { "username": null, "password": "{{EncryptForTest("pw", wrongKey)}}" } },
                { "id": "bad-item-key", "type": 1, "key": "not-an-encstring", "name": "{{EncryptForTest("Also Unreadable", userKey)}}" },
                { "id": "good", "type": 1, "name": "{{EncryptForTest("Good Server", userKey)}}",
                  "login": { "username": null, "password": "{{EncryptForTest("pw", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().ContainSingle().Which.ItemRef.Should().Be("good");

        var resolve = () => provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "corrupt" });
        (await resolve.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Couldn't decrypt Bitwarden item 'corrupt'.")
            .WithInnerException<CryptographicException>();
    }

    // ---- Items in the trash, issue #485 ----

    /// <summary>
    /// <c>/api/sync</c> returns trashed items too, with <c>deletedDate</c> set. Browse flags them (the picker hides them; the
    /// edit dialog marks a binding to one), and resolving one fails rather than sending a stale password.
    /// </summary>
    [Fact]
    public async Task TrashedItems_AreFlaggedInBrowse_AndCannotBeResolved()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "old", "type": 1, "name": "{{EncryptForTest("test-key", userKey)}}", "deletedDate": "2026-12-01T10:00:00.000000Z",
                  "login": { "username": null, "password": "{{EncryptForTest("key-pasted-as-password", userKey)}}" } },
                { "id": "live", "type": 1, "name": "{{EncryptForTest("Live Server", userKey)}}", "deletedDate": null,
                  "login": { "username": "{{EncryptForTest("root", userKey)}}", "password": "{{EncryptForTest("pw", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "old", DisplayName = "test-key", InTrash = true },
            new { ItemRef = "live", DisplayName = "Live Server", InTrash = false },
        });

        var resolve = () => provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "old" });
        (await resolve.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Bitwarden item 'old' is in the trash: restore it, or pick another item for this connection.");

        using var resolved = await provider.ResolveAsync(
            new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "live" }, TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(resolved.Secret!).Should().Be("pw");
    }

    /// <summary>A trashed organization item wouldn't be shown anyway, so it doesn't count as one hidden for want of a key (issue #384's notice).</summary>
    [Fact]
    public async Task TrashedOrganizationItem_WithoutItsOrganizationKey_IsNotCountedInTheBrowseNotice()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        var org = OrganizationVault.Create(userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [ { "id": "org-1", "key": "{{org.WrappedOrgKey}}" } ] },
              "ciphers": [
                { "id": "personal", "type": 1, "name": "{{org.PersonalName}}" },
                { "id": "shared", "type": 1, "organizationId": "org-1", "name": "{{org.SharedName}}", "deletedDate": "2026-12-01T10:00:00Z",
                  "login": { "username": null, "password": "{{org.SharedPassword}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().ContainSingle().Which.ItemRef.Should().Be("personal");
        provider.BrowseNotice.Should().BeNull();
    }

    // ---- SSH Key items (cipher type 5), issue #283 ----

    private const string TestPrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nnot-a-real-key\n-----END OPENSSH PRIVATE KEY-----\n";

    [Fact]
    public async Task SshKeyItem_Personal_BrowsesAsAKeyWithItsFingerprint_AndResolvesToPrivateKeyOnly()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "login", "type": 1, "name": "{{EncryptForTest("Web Server", userKey)}}", "sshKey": null,
                  "login": { "username": "{{EncryptForTest("root", userKey)}}", "password": "{{EncryptForTest("pw", userKey)}}" } },
                { "id": "key", "type": 5, "name": "{{EncryptForTest("Deploy Key", userKey)}}", "login": null,
                  "sshKey": { "privateKey": "{{EncryptForTest(TestPrivateKey, userKey)}}",
                              "publicKey": "{{EncryptForTest("ssh-ed25519 AAAA", userKey)}}",
                              "keyFingerprint": "{{EncryptForTest("SHA256:abc123", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "login", DisplayName = "Web Server", Username = (string?)"root", Kind = CredentialKind.Password, KeyFingerprint = (string?)null },
            new { ItemRef = "key", DisplayName = "Deploy Key", Username = (string?)null, Kind = CredentialKind.SshKey, KeyFingerprint = (string?)"SHA256:abc123" },
        });

        using var resolved = await provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "key" }, TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(resolved.PrivateKey!).Should().Be(TestPrivateKey);
        resolved.Secret.Should().BeNull();
        resolved.Username.Should().BeNull();
    }

    [Fact]
    public async Task SshKeyItem_InAnOrganization_WithItsOwnItemKey_ResolvesToPrivateKey()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var rsa = RSA.Create(2048);
        var orgKey = RandomNumberGenerator.GetBytes(64);
        var wrappedOrgKey = "4." + Convert.ToBase64String(rsa.Encrypt(orgKey, RSAEncryptionPadding.OaepSHA1));
        var privateKey = EncryptForTest(rsa.ExportPkcs8PrivateKey(), userKey);
        var itemKey = RandomNumberGenerator.GetBytes(64);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{privateKey}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [ { "id": "org-1", "key": "{{wrappedOrgKey}}" } ] },
              "ciphers": [
                { "id": "key", "type": 5, "organizationId": "org-1", "key": "{{EncryptForTest(itemKey, orgKey)}}",
                  "name": "{{EncryptForTest("Shared Key", itemKey)}}", "login": null,
                  "sshKey": { "privateKey": "{{EncryptForTest(TestPrivateKey, itemKey)}}",
                              "publicKey": "{{EncryptForTest("ssh-ed25519 AAAA", itemKey)}}",
                              "keyFingerprint": "{{EncryptForTest("SHA256:shared", itemKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { ItemRef = "key", DisplayName = "Shared Key", Kind = CredentialKind.SshKey, KeyFingerprint = "SHA256:shared" });
        using var resolved = await provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "key" }, TestContext.Current.CancellationToken);
        Encoding.UTF8.GetString(resolved.PrivateKey!).Should().Be(TestPrivateKey);
        resolved.Secret.Should().BeNull();
    }

    [Fact]
    public async Task SshKeyItem_WithANullSshKeyObject_IsSkipped_AndCannotBeResolved()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "empty-key", "type": 5, "name": "{{EncryptForTest("Broken Key", userKey)}}", "login": null, "sshKey": null },
                { "id": "good", "type": 1, "name": "{{EncryptForTest("Good Server", userKey)}}",
                  "login": { "username": null, "password": "{{EncryptForTest("pw", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);

        var items = await provider.BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().ContainSingle().Which.ItemRef.Should().Be("good");
        var resolve = () => provider.ResolveAsync(new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "empty-key" });
        (await resolve.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Bitwarden item 'empty-key' has no private key to supply.");
    }

    // ---- Where each item lives: personal vault/folder or organization/collections, issue #285 ----

    [Fact]
    public async Task BrowseAsync_PersonalItems_ShowMyVault_AndTheFolderWhenThereIsOne()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "folders": [ { "id": "folder-1", "name": "{{EncryptForTest("Servers", userKey)}}" } ],
              "collections": [],
              "ciphers": [
                { "id": "loose", "type": 1, "folderId": null, "collectionIds": [], "name": "{{EncryptForTest("Loose", userKey)}}" },
                { "id": "filed", "type": 1, "folderId": "folder-1", "collectionIds": [], "name": "{{EncryptForTest("Filed", userKey)}}" },
                { "id": "filed-too", "type": 1, "folderId": "folder-1", "name": "{{EncryptForTest("Filed Too", userKey)}}" }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var items = await MakeProvider(client).BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "loose", Location = "My vault" },
            new { ItemRef = "filed", Location = "My vault › Servers" },
            new { ItemRef = "filed-too", Location = "My vault › Servers" },
        });
    }

    [Fact]
    public async Task BrowseAsync_OrganizationItems_ShowTheOrgAndEveryCollection_WithAFallbackForAnUndecryptableName()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var rsa = RSA.Create(2048);
        var orgKey = RandomNumberGenerator.GetBytes(64);
        var wrongKey = RandomNumberGenerator.GetBytes(64);
        var wrappedOrgKey = "4." + Convert.ToBase64String(rsa.Encrypt(orgKey, RSAEncryptionPadding.OaepSHA1));
        var privateKey = EncryptForTest(rsa.ExportPkcs8PrivateKey(), userKey);

        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"a","refresh_token":"r","Key":"{{keyEncString}}","PrivateKey":"{{privateKey}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [ { "id": "org-1", "name": "Automation", "key": "{{wrappedOrgKey}}" } ] },
              "folders": [],
              "collections": [
                { "id": "col-infra", "organizationId": "org-1", "name": "{{EncryptForTest("infra", orgKey)}}" },
                { "id": "col-health", "organizationId": "org-1", "name": "{{EncryptForTest("health", orgKey)}}" },
                { "id": "col-broken", "organizationId": "org-1", "name": "{{EncryptForTest("secret", wrongKey)}}" }
              ],
              "ciphers": [
                { "id": "one", "type": 1, "organizationId": "org-1", "collectionIds": [ "col-infra" ],
                  "name": "{{EncryptForTest("One", orgKey)}}" },
                { "id": "several", "type": 1, "organizationId": "org-1", "collectionIds": [ "col-infra", "col-health" ],
                  "name": "{{EncryptForTest("Several", orgKey)}}" },
                { "id": "broken", "type": 1, "organizationId": "org-1", "collectionIds": [ "col-broken" ],
                  "name": "{{EncryptForTest("Broken Collection", orgKey)}}" },
                { "id": "none", "type": 1, "organizationId": "org-1", "collectionIds": [],
                  "name": "{{EncryptForTest("No Collection", orgKey)}}" }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var items = await MakeProvider(client).BrowseAsync(TestContext.Current.CancellationToken);

        items.Should().BeEquivalentTo(new[]
        {
            new { ItemRef = "one", Location = "Automation › infra" },
            new { ItemRef = "several", Location = "Automation › health, infra" },
            new { ItemRef = "broken", Location = "Automation › (unknown collection)" },
            new { ItemRef = "none", Location = "Automation" },
        });
    }

    // ----- mid-session token expiry, refresh, and session verification (issue #500) -----

    [Fact]
    public async Task ResolveAsync_WhenAccessTokenExpires_RefreshesSilentlyAndResolvesCredential()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"initial-token","refresh_token":"initial-refresh","Key":"{{keyEncString}}"}""";
        server.RefreshResponseBody = """{"access_token":"refreshed-token","refresh_token":"rotated-refresh"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "ssh-1", "type": 1, "name": "{{EncryptForTest("Server", userKey)}}",
                  "login": { "username": "{{EncryptForTest("ops", userKey)}}", "password": "{{EncryptForTest("s3cr3t", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        // Expire the original access token so /api/sync answers 401 until the client refreshes.
        server.RequiredAccessToken = "refreshed-token";

        var provider = MakeProvider(client);
        using var cred = await provider.ResolveAsync(
            new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "ssh-1" },
            TestContext.Current.CancellationToken);

        cred.Username.Should().Be("ops");
        Encoding.UTF8.GetString(cred.Secret!).Should().Be("s3cr3t");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        server.RefreshCallCount.Should().Be(1);
        server.SyncCallCount.Should().Be(2, "initial 401 followed by one retry with the fresh token");
        server.LastRefreshTokenReceived.Should().Be("initial-refresh");

        // A subsequent resolve reuses the refreshed access token without another refresh call.
        using var second = await provider.ResolveAsync(
            new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "ssh-1" },
            TestContext.Current.CancellationToken);
        second.Username.Should().Be("ops");
        server.RefreshCallCount.Should().Be(1);
    }

    [Fact]
    public async Task SyncAsync_WhenRefreshTokenRotates_UsesTheRotatedTokenOnTheNextExpiry()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        server.RequiredAccessToken = "token-2";
        server.RefreshResponseBody = """{"access_token":"token-2","refresh_token":"refresh-2"}""";
        await client.SyncAsync(TestContext.Current.CancellationToken);
        server.LastRefreshTokenReceived.Should().Be("refresh-1");

        server.RequiredAccessToken = "token-3";
        server.RefreshResponseBody = """{"access_token":"token-3","refresh_token":"refresh-3"}""";
        await client.SyncAsync(TestContext.Current.CancellationToken);
        server.LastRefreshTokenReceived.Should().Be("refresh-2");
        server.RefreshCallCount.Should().Be(2);
    }

    [Fact]
    public async Task SyncAsync_ConcurrentCallsHitting401_ShareOneRefreshGrant()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","refresh_token":"single-use-refresh","Key":"{{keyEncString}}"}""";
        server.RefreshResponseBody = """{"access_token":"fresh-token","refresh_token":"next-refresh"}""";
        server.RequiredAccessToken = "fresh-token";
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldRefreshUntil = releaseRefresh.Task;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var first = client.SyncAsync(TestContext.Current.CancellationToken);
        await server.RefreshRequested.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var second = client.SyncAsync(TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        releaseRefresh.SetResult();

        await Task.WhenAll(first, second);

        server.RefreshCallCount.Should().Be(1, "concurrent 401s must not race on a single-use rotated refresh token");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
    }

    [Fact]
    public async Task ResolveAsync_WhenRefreshIsRefused_LocksTheVault_RaisesStatusChanged_AndThrowsVaultUnavailableException()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","refresh_token":"revoked-refresh","Key":"{{keyEncString}}"}""";
        server.RequiredAccessToken = "unobtainable";
        server.RefreshStatusCode = (int)HttpStatusCode.BadRequest;
        server.RefreshResponseBody = """{"error":"invalid_grant"}""";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var seen = new List<BitwardenAuthStatus>();
        client.StatusChanged += (_, _) => seen.Add(client.CheckStatus());

        var provider = MakeProvider(client);
        var ex = await provider.Invoking(p => p.ResolveAsync(
                new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" },
                TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.Locked);
        ex.Which.Message.Should().Contain("Bitwarden").And.Contain("expired");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        client.AccountEmail.Should().Be(Email, "locking keeps the account email so Unlock only asks for the master password");
        seen.Should().Equal(BitwardenAuthStatus.Locked);
    }

    [Fact]
    public async Task ResolveAsync_WhenNoRefreshTokenIsHeld_AndAccessTokenExpires_LocksTheVault_AndThrowsVaultUnavailableException()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","Key":"{{keyEncString}}"}""";
        server.RequiredAccessToken = "fresh-token";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var provider = MakeProvider(client);
        var ex = await provider.Invoking(p => p.ResolveAsync(
                new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" },
                TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.Locked);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        server.RefreshCallCount.Should().Be(0);
    }

    [Fact]
    public async Task ResolveAsync_WhenRefreshedAccessTokenIsStillRejectedWith401_LocksWithoutLooping()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.RefreshResponseBody = """{"access_token":"still-rejected-token","refresh_token":"refresh-2"}""";
        server.RequiredAccessToken = "never-matches";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var provider = MakeProvider(client);
        var ex = await provider.Invoking(p => p.ResolveAsync(
                new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" },
                TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.Locked);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        server.RefreshCallCount.Should().Be(1);
        server.SyncCallCount.Should().Be(2);
    }

    [Fact]
    public async Task ResolveAsync_WhenRefreshHitsServerError_LeavesVaultUnlocked_AndReportsUnreachable()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.RequiredAccessToken = "fresh-token";
        server.RefreshStatusCode = (int)HttpStatusCode.ServiceUnavailable;
        server.RefreshResponseBody = "";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var provider = MakeProvider(client);
        var ex = await provider.Invoking(p => p.ResolveAsync(
                new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" },
                TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.NotRunning, "a server outage offers Retry rather than prompting for the master password");
        ex.Which.Message.Should().Contain("Bitwarden").And.Contain("503");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked, "a transient 5xx must not discard the user's session");
        client.ServerError.Should().Contain("503");
    }

    [Fact]
    public async Task ResolveAsync_WhenServerIsUnreachable_LeavesVaultUnlocked_AndThrowsNotRunning()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        server.Dispose();

        var provider = MakeProvider(client);
        var ex = await provider.Invoking(p => p.ResolveAsync(
                new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "any" },
                TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.NotRunning);
        ex.Which.InnerException.Should().BeOfType<HttpRequestException>();
        ex.Which.Message.Should().Contain(server.BaseUrl).And.Contain(ex.Which.InnerException!.Message);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        client.ServerError.Should().Contain(ex.Which.InnerException!.Message);
    }

    [Fact]
    public async Task ResolveAsync_WhenSyncReturnsServerError_ThrowsNotRunning_UpdatesStatusChanged_AndRecoversOnceServerAnswers()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "item-1", "type": 1, "name": "{{EncryptForTest("prod", userKey)}}",
                  "login": { "username": "{{EncryptForTest("admin", userKey)}}", "password": "{{EncryptForTest("secret", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var errorsSeen = new List<string?>();
        client.StatusChanged += (_, _) => errorsSeen.Add(client.ServerError);

        server.SyncStatusCode = (int)HttpStatusCode.ServiceUnavailable;
        var provider = MakeProvider(client);
        var reference = new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "item-1" };

        var ex = await provider.Invoking(p => p.ResolveAsync(reference, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        ex.Which.Problem.Should().Be(VaultProblem.NotRunning);
        ex.Which.Message.Should().Contain(server.BaseUrl).And.Contain("503");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        client.ServerError.Should().Contain("503");

        server.SyncStatusCode = 200;
        using var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken);
        material.Username.Should().Be("admin");
        Encoding.UTF8.GetString(material.Secret!).Should().Be("secret");
        client.ServerError.Should().BeNull();
        errorsSeen.Should().HaveCount(2);
        errorsSeen[0].Should().Contain("503");
        errorsSeen[1].Should().BeNull();
    }

    [Fact]
    public async Task VerifySessionAsync_WhenRefreshHitsServerError_ReportsUnreachableWithoutLocking()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"expired-token","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.RequiredAccessToken = "fresh-token";
        server.RefreshStatusCode = (int)HttpStatusCode.ServiceUnavailable;
        server.RefreshResponseBody = "";

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var check = await client.VerifySessionAsync(TestContext.Current.CancellationToken);

        check.Status.Should().Be(BitwardenAuthStatus.Unlocked);
        check.Error.Should().Contain("Could not reach").And.Contain("503");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        client.ServerError.Should().Be(check.Error);
    }

    [Fact]
    public async Task VerifySessionAsync_WhenServerHangs_TimesOutPromptlyWithoutLocking()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldRevisionDateUntil = release.Task;

        using var client = MakeClient(server.BaseUrl);
        client.VerifyTimeout = TimeSpan.FromMilliseconds(150);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        var started = DateTimeOffset.UtcNow;
        var check = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        var elapsed = DateTimeOffset.UtcNow - started;
        release.SetResult();

        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        check.Status.Should().Be(BitwardenAuthStatus.Unlocked);
        check.Error.Should().Contain("Could not reach").And.Contain("timed out");
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);
        client.ServerError.Should().Be(check.Error);
    }

    [Fact]
    public async Task ResolveAsync_WhenAnOlderRequestFailsAfterANewerRequestSucceeded_DoesNotMarkServerUnreachable()
    {
        var (userKey, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "item-1", "type": 1, "name": "{{EncryptForTest("prod", userKey)}}",
                  "login": { "username": "{{EncryptForTest("admin", userKey)}}", "password": "{{EncryptForTest("secret", userKey)}}" } }
              ]
            }
            """;

        using var client = MakeClient(server.BaseUrl);
        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
        var provider = MakeProvider(client);
        var reference = new CredentialReference { ProviderId = BitwardenProvider.Id, ItemRef = "item-1" };

        var statusChanges = 0;
        client.StatusChanged += (_, _) => statusChanges++;

        // Start a request that will hang and later fail with 503.
        var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.SyncStatusCode = (int)HttpStatusCode.ServiceUnavailable;
        server.HoldSyncUntil = releaseStale.Task;
        var staleResolve = provider.ResolveAsync(reference, TestContext.Current.CancellationToken);
        await server.SyncRequested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Server recovers and a newer request succeeds.
        server.HoldSyncUntil = null;
        server.SyncStatusCode = 200;
        using (var material = await provider.ResolveAsync(reference, TestContext.Current.CancellationToken))
            material.Username.Should().Be("admin");

        // Now the stale request finishes with 503: it still throws for its caller, but must not flip reachability.
        releaseStale.SetResult();
        var ex = await FluentActions.Awaiting(() => staleResolve).Should().ThrowAsync<VaultUnavailableException>();
        ex.Which.Problem.Should().Be(VaultProblem.NotRunning);
        client.ServerError.Should().BeNull();
        statusChanges.Should().Be(0);
    }

    [Fact]
    public async Task VerifySessionAsync_RefreshesAnExpiredToken_LocksWhenRefused_AndReportsServerErrorsWithoutLocking()
    {
        var (_, keyEncString) = BuildUserKeyEncString();
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";

        using var client = MakeClient(server.BaseUrl);

        // Logged out: no network call.
        var loggedOut = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        loggedOut.Status.Should().Be(BitwardenAuthStatus.Unauthenticated);
        loggedOut.Error.Should().BeNull();
        server.RevisionDateCallCount.Should().Be(0);

        (await client.LoginAsync(Email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

        // Expired token with working refresh: silently refreshes and stays unlocked.
        server.RequiredAccessToken = "token-2";
        server.RefreshResponseBody = """{"access_token":"token-2","refresh_token":"refresh-2"}""";
        var refreshed = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        refreshed.Status.Should().Be(BitwardenAuthStatus.Unlocked);
        refreshed.Error.Should().BeNull();
        server.RefreshCallCount.Should().Be(1);

        // Transient server error on revision-date: reports error without locking.
        server.RevisionDateStatusCode = (int)HttpStatusCode.ServiceUnavailable;
        var unavailable = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        unavailable.Status.Should().Be(BitwardenAuthStatus.Unlocked);
        unavailable.Error.Should().Contain("Could not reach");

        // Expired token with refused refresh: locks the vault and raises StatusChanged.
        server.RevisionDateStatusCode = 200;
        server.RequiredAccessToken = "token-3";
        server.RefreshStatusCode = (int)HttpStatusCode.BadRequest;
        var statusChanges = new List<BitwardenAuthStatus>();
        client.StatusChanged += (_, _) => statusChanges.Add(client.CheckStatus());

        var expired = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        expired.Status.Should().Be(BitwardenAuthStatus.Locked);
        expired.Error.Should().BeNull();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        statusChanges.Should().Equal(BitwardenAuthStatus.Locked);

        // Already locked: makes no further network call.
        var countBefore = server.RevisionDateCallCount;
        var stillLocked = await client.VerifySessionAsync(TestContext.Current.CancellationToken);
        stillLocked.Status.Should().Be(BitwardenAuthStatus.Locked);
        server.RevisionDateCallCount.Should().Be(countBefore);
    }

    [Fact]
    public async Task SyncAsync_WhenDeviceWasRemembered_AndRefreshTokenRotates_RePersistsTheNewRefreshToken()
    {
        Assert.SkipUnless(OsKeychainProviderTests.CanRun, PersistenceSkipReason);

        var email = UniqueEmail();
        var (_, keyEncString) = BuildUserKeyEncString(email);
        using var server = new FakeVaultwardenServer();
        server.TokenResponseBody = $$"""{"access_token":"token-1","refresh_token":"refresh-1","Key":"{{keyEncString}}"}""";
        server.RefreshResponseBody = """{"access_token":"token-2","refresh_token":"rotated-mid-session"}""";

        using var client = MakeClient(server.BaseUrl);
        try
        {
            (await client.LoginAsync(email, MasterPassword, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();
            (await client.RememberThisDeviceAsync(TestContext.Current.CancellationToken)).Should().BeTrue();

            server.RequiredAccessToken = "token-2";
            await client.SyncAsync(TestContext.Current.CancellationToken);

            // A fresh client restoring from the OS keychain must send the rotated refresh token.
            server.RefreshResponseBody = """{"access_token":"token-3","refresh_token":"rotated-on-restart"}""";
            using var freshClient = MakeClient(server.BaseUrl);
            var restored = await freshClient.TryAutoUnlockAsync(email, TestContext.Current.CancellationToken);

            restored.Should().Be(BitwardenAutoUnlockResult.Unlocked);
            server.LastRefreshTokenReceived.Should().Be("rotated-mid-session");
        }
        finally
        {
            await client.ForgetDeviceAsync(email, TestContext.Current.CancellationToken);
        }
    }

    private static BitwardenProvider MakeProvider(BitwardenApiClient client) =>
        new(client, NullLogger<BitwardenProvider>.Instance);

    private static BitwardenApiClient MakeClient(string baseUrl) =>
        new(new BitwardenProviderOptions { BaseUrl = baseUrl, DeviceIdentifier = Guid.NewGuid().ToString() },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);

    /// <summary>A fresh, unique email per test that needs a real OS-keychain round-trip, so parallel test runs never collide on the same keychain target.</summary>
    private static string UniqueEmail() => $"test-{Guid.NewGuid():N}@example.com";

    /// <summary>
    /// Builds a "Key" EncString the same way a real server would: a random 64-byte user symmetric key,
    /// AES-CBC+HMAC-encrypted with the *actual* StretchedMasterKey BitwardenApiClient will
    /// independently derive from <paramref name="email"/>/<see cref="MasterPassword"/> under the fake
    /// server's advertised (fast, test-only) KDF params - so a real decrypt has to succeed for these
    /// tests to pass, not just a canned response shape.
    /// </summary>
    private static (byte[] UserKey, string KeyEncString) BuildUserKeyEncString(string email = Email)
    {
        var masterKey = BitwardenCrypto.DeriveMasterKey(MasterPassword, email, FakeVaultwardenServer.Kdf);
        var stretchedKey = BitwardenCrypto.StretchKey(masterKey);
        var userKey = RandomNumberGenerator.GetBytes(64);
        var keyEncString = EncryptForTest(userKey, stretchedKey);
        return (userKey, keyEncString);
    }

    private static string EncryptForTest(string plaintext, byte[] key) => FakeVaultwardenServer.Encrypt(plaintext, key);

    private static string EncryptForTest(byte[] plainBytes, byte[] key) => FakeVaultwardenServer.Encrypt(plainBytes, key);
}
