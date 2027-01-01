using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using PolyTerm.App.Import;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

public sealed class MRemoteNgImporterTests
{
    private static ImportResult ImportXml(string xml) =>
        MRemoteNgImporter.Import(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

    private static string Nested(int depth) =>
        "<Connections>" + string.Concat(Enumerable.Repeat("<Node Type=\"Container\">", depth)) +
        string.Concat(Enumerable.Repeat("</Node>", depth)) + "</Connections>";

    /// <summary>20,000 folders in each other used to run out of stack, which ends the app (issue #770).</summary>
    [Theory]
    [InlineData(ImportResult.MaxFolderDepth + 1)]
    [InlineData(20_000)]
    public void Import_FoldersNestedTooDeep_IsRefused(int depth)
    {
        var import = () => ImportXml(Nested(depth));

        import.Should().Throw<FormatException>().WithMessage("*nested*");
    }

    [Fact]
    public void Import_FoldersNestedToTheLimit_AreAllImported() =>
        ImportXml(Nested(ImportResult.MaxFolderDepth)).Profiles.Should().HaveCount(ImportResult.MaxFolderDepth);

    [Fact]
    public void Import_RootLevelSshConnection_MapsCorrectly()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Port="22" Username="alice" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().ContainSingle();
        var profile = result.Profiles[0];
        profile.Name.Should().Be("MyServer");
        profile.ProtocolId.Should().Be("ssh");
        profile.Host.Should().Be("10.0.0.1");
        profile.Port.Should().Be(22);
        profile.Settings.Should().ContainKey("username")
            .WhoseValue.GetString().Should().Be("alice");
    }

    [Theory]
    [InlineData("SSH2", "ssh")]
    [InlineData("SSH1", "ssh")]
    [InlineData("RDP", "rdp")]
    [InlineData("VNC", "vnc")]
    public void Import_MapsMRemoteNgProtocol_ToExpectedProtocolId(string mrnProtocol, string expected)
    {
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Session1" Type="Connection" Protocol="{mrnProtocol}" Hostname="host.example.com" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().ContainSingle();
        result.Profiles[0].ProtocolId.Should().Be(expected);
    }

    [Fact]
    public void Import_UnsupportedProtocol_IsSkippedWithReason()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="PuttySession" Type="Connection" Protocol="RAW" Hostname="host.example.com" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().BeEmpty();
        result.Skipped.Should().ContainSingle(s => s.Contains("PuttySession") && s.Contains("RAW"));
    }

    /// <summary>Unknown *node* types (not unsupported protocols) are silently skipped — no entry added to Skipped at all. Verified against the source comment ("Unknown / unsupported types (e.g. PuttySession) — skip silently") since this is easy to get backwards from the protocol-skip case above.</summary>
    [Fact]
    public void Import_UnknownNodeType_IsSilentlyIgnored_NoSkippedEntry()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="SomethingElse" Type="PuttySession" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().BeEmpty();
        result.Skipped.Should().BeEmpty();
    }

    [Fact]
    public void Import_MissingPort_FallsBackToProtocolDefault()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="NoPort" Type="Connection" Protocol="RDP" Hostname="host.example.com" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().ContainSingle();
        result.Profiles[0].Port.Should().Be(3389);
    }

    [Fact]
    public void Import_NestedFolders_CreateChainWithParentsBeforeChildren()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Servers" Type="Container">
                <Node Name="Prod" Type="Container">
                  <Node Name="ProdServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.5" Port="22" Username="admin" />
                </Node>
              </Node>
            </Connections>
            """;

        var result = ImportXml(xml);

        var outer = result.Profiles.Single(p => p.Name == "Servers");
        var inner = result.Profiles.Single(p => p.Name == "Prod");
        var session = result.Profiles.Single(p => p.Name == "ProdServer");

        outer.IsFolder.Should().BeTrue();
        outer.ParentId.Should().BeNull();
        inner.IsFolder.Should().BeTrue();
        inner.ParentId.Should().Be(outer.Id);
        session.ParentId.Should().Be(inner.Id);

        var order = result.Profiles.ToList();
        order.IndexOf(outer).Should().BeLessThan(order.IndexOf(inner));
        order.IndexOf(inner).Should().BeLessThan(order.IndexOf(session));
    }

    [Fact]
    public void Import_NeverAttachesCredentialDirectly_EvenWhenAPasswordDecryptsSuccessfully()
    {
        // Attaching a real Credential means writing to the OS keychain (async I/O) — deliberately
        // the caller's job (MainWindow.ImportMRemoteNg_Click), not this pure XML-parsing importer's.
        // See MRemoteNgPasswordCryptoTests for the actual decryption coverage.
        var encrypted = EncryptForTest("hunter2", "mR3m");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Username="alice" Password="{encrypted}" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles[0].Credential.Should().BeNull();
        result.Profiles[0].Settings.Should().NotContainKey("password");
        result.DecryptedPasswords.Should().ContainKey(result.Profiles[0].Id).WhoseValue.Should().Be("hunter2");
    }

    [Fact]
    public void Import_DecryptsPassword_WithMRemoteNgsDefaultMasterPassword_WhenNoneIsGiven()
    {
        var encrypted = EncryptForTest("s3cr3t", "mR3m");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Password="{encrypted}" />
            </Connections>
            """;

        var result = ImportXml(xml); // no master password argument — should default to "mR3m"

        result.DecryptedPasswords.Should().ContainKey(result.Profiles[0].Id).WhoseValue.Should().Be("s3cr3t");
        result.PasswordDecryptFailedCount.Should().Be(0);
    }

    [Fact]
    public void Import_DecryptsPassword_WithAnExplicitlyProvidedMasterPassword()
    {
        var encrypted = EncryptForTest("s3cr3t", "correct-horse-battery-staple");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Password="{encrypted}" />
            </Connections>
            """;

        var result = MRemoteNgImporter.Import(new MemoryStream(Encoding.UTF8.GetBytes(xml)), "correct-horse-battery-staple");

        result.DecryptedPasswords.Should().ContainKey(result.Profiles[0].Id).WhoseValue.Should().Be("s3cr3t");
    }

    [Fact]
    public void Import_CountsFailedDecryption_WithoutThrowing_WhenMasterPasswordIsWrong()
    {
        var encrypted = EncryptForTest("s3cr3t", "the-real-password");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Password="{encrypted}" />
            </Connections>
            """;

        var result = ImportXml(xml); // tries the wrong (default) master password

        result.Profiles.Should().ContainSingle("import proceeds even though the password didn't decrypt");
        result.DecryptedPasswords.Should().BeEmpty();
        result.PasswordDecryptFailedCount.Should().Be(1);
    }

    [Fact]
    public void Import_TreatsAnEmptyPasswordAttribute_AsNoPassword_NotAFailure()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="MyServer" Type="Connection" Protocol="SSH2" Hostname="10.0.0.1" Password="" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.DecryptedPasswords.Should().BeEmpty();
        result.PasswordDecryptFailedCount.Should().Be(0);
    }

    // Mirrors mRemoteNG's own AeadCryptographyProvider.SimpleEncrypt exactly (random salt/nonce, salt
    // as AAD, tag appended to ciphertext) — same helper as MRemoteNgPasswordCryptoTests, duplicated
    // here so this test file doesn't depend on that one's internals.
    internal static string EncryptForTest(string plainText, string password)
    {
        var salt = new byte[16];
        var nonce = new byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(salt);
        System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);

        var passwordBytes = Org.BouncyCastle.Crypto.PbeParametersGenerator.Pkcs5PasswordToBytes(password.ToCharArray());
        var generator = new Org.BouncyCastle.Crypto.Generators.Pkcs5S2ParametersGenerator(new Org.BouncyCastle.Crypto.Digests.Sha1Digest());
        generator.Init(passwordBytes, salt, 1000);
        var key = ((Org.BouncyCastle.Crypto.Parameters.KeyParameter)generator.GenerateDerivedMacParameters(256)).GetKey();

        var cipher = new Org.BouncyCastle.Crypto.Modes.GcmBlockCipher(new Org.BouncyCastle.Crypto.Engines.AesEngine());
        cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.AeadParameters(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key), 128, nonce, salt));

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherText = new byte[cipher.GetOutputSize(plainBytes.Length)];
        var len = cipher.ProcessBytes(plainBytes, 0, plainBytes.Length, cipherText, 0);
        len += cipher.DoFinal(cipherText, len);

        var blob = new byte[salt.Length + nonce.Length + len];
        Buffer.BlockCopy(salt, 0, blob, 0, salt.Length);
        Buffer.BlockCopy(nonce, 0, blob, salt.Length, nonce.Length);
        Buffer.BlockCopy(cipherText, 0, blob, salt.Length + nonce.Length, len);

        return Convert.ToBase64String(blob);
    }

    [Fact]
    public void Import_MalformedXml_ThrowsFormatException()
    {
        var act = () => ImportXml("this is not xml at all <<<");

        act.Should().Throw<FormatException>().WithMessage("*not valid XML*");
    }

    [Fact]
    public void Import_WrongRootElement_ThrowsFormatException()
    {
        var xml = """<?xml version="1.0"?><NotConnections></NotConnections>""";

        var act = () => ImportXml(xml);

        act.Should().Throw<FormatException>().WithMessage("*Connections*");
    }

    [Fact]
    public void Import_FolderWithDefaults_MapsHostPortUsernameAndDecryptedPassword()
    {
        var encrypted = EncryptForTest("folder-secret", "mR3m");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Prod" Type="Container" Hostname="10.0.0.10" Port="2222" Username="ops" Password="{encrypted}" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().ContainSingle();
        var folder = result.Profiles[0];
        folder.IsFolder.Should().BeTrue();
        folder.Host.Should().Be("10.0.0.10");
        folder.Port.Should().Be(2222);
        folder.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey)
            .WhoseValue.GetString().Should().Be("ops");
        folder.Credential.Should().BeNull();
        folder.Inherit.Should().Be(InheritanceMask.None);
        result.DecryptedPasswords.Should().ContainKey(folder.Id).WhoseValue.Should().Be("folder-secret");
        result.PasswordDecryptFailedCount.Should().Be(0);
    }

    [Fact]
    public void Import_FolderWithoutDefaultsOrBlankValues_StoresNullAndOmitsUsername()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Minimal" Type="Container" />
              <Node Name="Blank" Type="Container" Hostname="   " Port="0" Username="  " Password="" />
              <Node Name="InvalidPort" Type="Container" Port="70000" />
            </Connections>
            """;

        var result = ImportXml(xml);

        result.Profiles.Should().HaveCount(3);
        foreach (var folder in result.Profiles)
        {
            folder.IsFolder.Should().BeTrue();
            folder.Host.Should().BeNull();
            folder.Port.Should().BeNull();
            folder.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
            folder.Credential.Should().BeNull();
            folder.Inherit.Should().Be(InheritanceMask.None);
        }
        result.DecryptedPasswords.Should().BeEmpty();
        result.PasswordDecryptFailedCount.Should().Be(0);
    }

    [Fact]
    public void Import_FolderPassword_CountsFailureWithWrongMasterPassword_AndDecryptsWithRightOne()
    {
        var encrypted = EncryptForTest("folder-vault-pass", "custom-master");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Prod" Type="Container" Username="ops" Password="{encrypted}" />
            </Connections>
            """;

        var failed = ImportXml(xml);
        failed.DecryptedPasswords.Should().BeEmpty();
        failed.PasswordDecryptFailedCount.Should().Be(1);

        var ok = MRemoteNgImporter.Import(new MemoryStream(Encoding.UTF8.GetBytes(xml)), "custom-master");
        var folder = ok.Profiles.Single();
        ok.PasswordDecryptFailedCount.Should().Be(0);
        ok.DecryptedPasswords.Should().ContainKey(folder.Id).WhoseValue.Should().Be("folder-vault-pass");
    }

    [Fact]
    public void Import_ConnectionWithInheritAttributes_SetsMaskCaseInsensitivelyAndClearsInheritedFields()
    {
        var stalePassword = EncryptForTest("stale-pass", "mR3m");
        var undecryptableStale = EncryptForTest("other-pass", "wrong-master");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Prod" Type="Container" Hostname="prod.example" Port="2222" Username="deploy">
                <Node Name="App1" Type="Connection" Protocol="SSH2"
                      Hostname="stale.example" Port="22" Username="stale-user" Password="{stalePassword}"
                      InheritHostname="True" InheritPort="true" InheritUsername="TRUE" InheritPassword="tRuE" />
                <Node Name="App2" Type="Connection" Protocol="RDP"
                      Password="{undecryptableStale}"
                      InheritHostname="False" InheritPort="false" InheritUsername="False" InheritPassword="True" />
              </Node>
            </Connections>
            """;

        var result = ImportXml(xml);

        var app1 = result.Profiles.Single(p => p.Name == "App1");
        app1.Inherit.Should().Be(InheritanceMask.All);
        app1.Host.Should().BeNull();
        app1.Port.Should().BeNull("an inherited port must stay null rather than substituting the protocol default");
        app1.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        app1.Credential.Should().BeNull();

        var app2 = result.Profiles.Single(p => p.Name == "App2");
        app2.Inherit.Should().Be(InheritanceMask.Credential);
        app2.Port.Should().Be(3389, "non-inherited missing port still falls back to the protocol default");

        result.DecryptedPasswords.Should().BeEmpty("passwords on InheritPassword=True connections are ignored");
        result.PasswordDecryptFailedCount.Should().Be(0, "ignored inherited passwords must not count as decrypt failures");
    }

    [Fact]
    public void Import_ConnectionWithInheritPortAndMissingPortAttribute_DoesNotSubstituteDefaultPort()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Servers" Type="Container" Port="3390">
                <Node Name="InheritedRdp" Type="Connection" Protocol="RDP" Hostname="10.0.0.5" InheritPort="True" />
                <Node Name="DefaultRdp" Type="Connection" Protocol="RDP" Hostname="10.0.0.6" InheritPort="False" />
              </Node>
            </Connections>
            """;

        var result = ImportXml(xml);

        var inheritedRdp = result.Profiles.Single(p => p.Name == "InheritedRdp");
        inheritedRdp.Inherit.Should().Be(InheritanceMask.Port);
        inheritedRdp.Port.Should().BeNull();

        var defaultRdp = result.Profiles.Single(p => p.Name == "DefaultRdp");
        defaultRdp.Inherit.Should().Be(InheritanceMask.None);
        defaultRdp.Port.Should().Be(3389);

        var byId = result.Profiles.ToDictionary(p => p.Id);
        ProfileInheritance.Resolve(inheritedRdp, byId).Port.Should().Be(3390);
        ProfileInheritance.Resolve(defaultRdp, byId).Port.Should().Be(3389);
    }

    [Fact]
    public void Import_ConnectionWithPartialInheritance_KeepsOwnFieldsAndInheritsOthers()
    {
        var ownPassword = EncryptForTest("own-pass", "mR3m");
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Prod" Type="Container" Hostname="prod.example" Port="2222" Username="deploy">
                <Node Name="Db1" Type="Connection" Protocol="SSH2"
                      Hostname="stale.example" Port="2202" Username="stale-user" Password="{ownPassword}"
                      InheritHostname="True" InheritPort="False" InheritUsername="True" InheritPassword="False" />
              </Node>
            </Connections>
            """;

        var result = ImportXml(xml);

        var db1 = result.Profiles.Single(p => p.Name == "Db1");
        db1.Inherit.Should().Be(InheritanceMask.Host | InheritanceMask.Settings);
        db1.Host.Should().BeNull();
        db1.Port.Should().Be(2202);
        db1.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        result.DecryptedPasswords.Should().ContainKey(db1.Id).WhoseValue.Should().Be("own-pass");

        var byId = result.Profiles.ToDictionary(p => p.Id);
        var resolved = ProfileInheritance.Resolve(db1, byId);
        resolved.Host.Should().Be("prod.example");
        resolved.Port.Should().Be(2202);
        resolved.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey)
            .WhoseValue.GetString().Should().Be("deploy");
    }

    [Fact]
    public async Task ImportAndPersist_NestedContainersWithInheritFlagsAndBlankValues_ResolveNearestFolderWins()
    {
        var outerPassword = EncryptForTest("outer-pass", "mR3m");
        var middleStalePassword = EncryptForTest("middle-stale", "wrong-master");
        var innerPassword = EncryptForTest("inner-pass", "mR3m");

        // Outer supplies all four defaults.
        // Middle sets InheritHostname/InheritPort/InheritPassword="True" alongside stale XML values
        // (matching how mRemoteNG serializes containers) and supplies its own Username.
        // Inner leaves Hostname/Username blank and overrides Port and Password.
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Connections>
              <Node Name="Outer" Type="Container"
                    Hostname="outer.example" Port="2222" Username="outer-user" Password="{outerPassword}">
                <Node Name="Middle" Type="Container"
                      Hostname="stale-mid.example" Port="3389" Username="mid-user" Password="{middleStalePassword}"
                      InheritHostname="True" InheritPort="True" InheritUsername="False" InheritPassword="True">
                  <Node Name="Inner" Type="Container"
                        Hostname="" Port="2200" Username="" Password="{innerPassword}">
                    <Node Name="Web1" Type="Connection" Protocol="SSH2"
                          InheritHostname="True" InheritPort="True" InheritUsername="True" InheritPassword="True" />
                  </Node>
                  <Node Name="Bastion" Type="Connection" Protocol="SSH2"
                        InheritHostname="True" InheritPort="True" InheritUsername="True" InheritPassword="True" />
                </Node>
              </Node>
            </Connections>
            """;

        var result = ImportXml(xml);

        var outer   = result.Profiles.Single(p => p.Name == "Outer");
        var middle  = result.Profiles.Single(p => p.Name == "Middle");
        var inner   = result.Profiles.Single(p => p.Name == "Inner");
        var web1    = result.Profiles.Single(p => p.Name == "Web1");
        var bastion = result.Profiles.Single(p => p.Name == "Bastion");

        // Middle's Inherit* fields were dropped so stale values cannot shadow Outer.
        middle.Host.Should().BeNull();
        middle.Port.Should().BeNull();
        middle.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey)
            .WhoseValue.GetString().Should().Be("mid-user");
        result.DecryptedPasswords.Should().NotContainKey(middle.Id);
        result.PasswordDecryptFailedCount.Should().Be(0);

        // Inner's blank values stay null/omitted while its explicit Port and Password are kept.
        inner.Host.Should().BeNull();
        inner.Port.Should().Be(2200);
        inner.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        result.DecryptedPasswords.Should().ContainKey(inner.Id).WhoseValue.Should().Be("inner-pass");

        var tempDir = Path.Combine(Path.GetTempPath(), $"polyterm-mremoteng-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(tempDir, "PolyTerm.db") });
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IProfileStore>();
            var writer = new RecordingCredentialWriter();

            var ct = TestContext.Current.CancellationToken;
            var importedPasswords = await WindowImports.PersistMRemoteNgImportAsync(result, store, writer, ct);

            importedPasswords.Should().Be(2);
            writer.Writes.Should().Equal(
                ($"PolyTerm/{outer.Id}", "outer-user", "outer-pass"),
                ($"PolyTerm/{inner.Id}", "", "inner-pass"));

            // Web1: Host from Outer, Port from Inner, Username from Middle, Credential from Inner.
            var resolvedWeb1 = await store.ResolveAsync(web1.Id, ct);
            resolvedWeb1.Host.Should().Be("outer.example");
            resolvedWeb1.Port.Should().Be(2200);
            resolvedWeb1.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey)
                .WhoseValue.GetString().Should().Be("mid-user");
            resolvedWeb1.Credential.Should().Be(new CredentialReference("os-keychain", $"PolyTerm/{inner.Id}|"));

            // Bastion (directly under Middle): Host, Port, and Credential fall through Middle to Outer;
            // Username comes from Middle.
            var resolvedBastion = await store.ResolveAsync(bastion.Id, ct);
            resolvedBastion.Host.Should().Be("outer.example");
            resolvedBastion.Port.Should().Be(2222);
            resolvedBastion.Settings.Should().ContainKey(ProfileInheritance.UsernameSettingKey)
                .WhoseValue.GetString().Should().Be("mid-user");
            resolvedBastion.Credential.Should().Be(new CredentialReference("os-keychain", $"PolyTerm/{outer.Id}|outer-user"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    internal sealed class RecordingCredentialWriter : ICredentialWriter
    {
        public List<(string Key, string Username, string Password)> Writes { get; } = [];

        public Task<CredentialReference> WriteAsync(string key, string username, string password, CancellationToken ct = default)
        {
            Writes.Add((key, username, password));
            return Task.FromResult(new CredentialReference("os-keychain", $"{key}|{username}"));
        }

        public Task DeleteAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }
}
