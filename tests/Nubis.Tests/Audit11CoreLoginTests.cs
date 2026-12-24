using System;
using System.Collections.Generic;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit11CoreLoginTests
{
    [Fact]
    public void HostEntry_Clone_DeepClonesJump()
    {
        var jump = new HostEntry { Label = "bastion", Address = "10.0.0.1", Username = "ec2-user" };
        var host = new HostEntry { Label = "app", Address = "10.0.0.2", Jump = jump };

        var clone = host.Clone();

        Assert.NotNull(clone.Jump);
        Assert.NotSame(jump, clone.Jump);
        Assert.Equal("bastion", clone.Jump!.Label);
        clone.Jump.Username = "other";
        Assert.Equal("ec2-user", host.Jump.Username);
    }

    [Fact]
    public void HostEntry_RefreshCredentialsFrom_UpdatesRdpSettingsAndDeepClonesJump()
    {
        var host = new HostEntry
        {
            Label = "win",
            Protocol = Protocol.Rdp,
            Address = "10.0.0.10",
            RdpGateway = null,
            RdpDisableNla = false,
            Jump = new HostEntry { Label = "old-jump", Address = "10.0.0.1" },
        };
        var freshJump = new HostEntry { Label = "new-jump", Address = "10.0.0.2", Username = "ops" };
        var fresh = new HostEntry
        {
            Label = "win",
            Protocol = Protocol.Rdp,
            Address = "10.0.0.10",
            RdpGateway = "gw.example.com:443",
            RdpDisableNla = true,
            Jump = freshJump,
        };

        var changed = host.RefreshCredentialsFrom(fresh);

        Assert.True(changed);
        Assert.Equal("gw.example.com:443", host.RdpGateway);
        Assert.True(host.RdpDisableNla);
        Assert.NotNull(host.Jump);
        Assert.NotSame(freshJump, host.Jump);
        Assert.Equal("new-jump", host.Jump!.Label);
    }

    [Fact]
    public void HostEntry_EffectiveUsername_FollowsVaultHostProfilePrecedence()
    {
        var profile = new CloudProfile { DefaultUsername = "cloud-default" };
        var hostNoUser = new HostEntry { Label = "h1", Address = "10.0.0.1" };
        Assert.Equal("cloud-default", hostNoUser.EffectiveUsername(profile));
        Assert.Equal("", hostNoUser.EffectiveUsername(null));

        var hostWithUser = new HostEntry { Label = "h2", Address = "10.0.0.2", Username = "host-user" };
        Assert.Equal("host-user", hostWithUser.EffectiveUsername(profile));
    }

    [Fact]
    public void BulkEdit_PortChange_ClearsOsDistro()
    {
        var h1 = new HostEntry { Label = "s1", Address = "10.0.0.1", Port = 22, OsDistro = "ubuntu" };
        var h2 = new HostEntry { Label = "s2", Address = "10.0.0.2", Port = 2222, OsDistro = "rocky" };

        var edit = new BulkEdit { Port = 2222 };
        var changed = edit.Apply(new List<HostEntry> { h1, h2 });

        Assert.Equal(1, changed);
        Assert.Equal(2222, h1.Port);
        Assert.Null(h1.OsDistro);
        Assert.Equal("rocky", h2.OsDistro);
    }

    [Fact]
    public void YamlGuard_RejectsInputOverMaxChars()
    {
        var oversized = new string('#', YamlGuard.MaxChars + 1);
        Assert.Throws<FormatException>(() => YamlGuard.Check(oversized));
    }

    [Fact]
    public void LoginConfig_ClientIdTrim_And_OwnerKeyCaseInsensitive()
    {
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        var cfgWithSpaces = new LoginConfig
        {
            Provider = LoginProviderKind.GitHub,
            ClientId = "  Iv1.abc  ",
            OwnerKey = "GitHub-123",
        };
        var who = new LoginIdentity(LoginProviderKind.GitHub, "octocat", "Octocat", "123");
        var state = LoginState.Create(who, cfgWithSpaces, orgMember: false, now.AddMinutes(-10));

        Assert.Equal("Iv1.abc", state.ClientId);
        Assert.True(state.Within(new LoginConfig { Provider = LoginProviderKind.GitHub, ClientId = "Iv1.abc" }, TimeSpan.FromHours(1), now));

        var ownerCheckCfg = new LoginConfig { Provider = LoginProviderKind.GitHub, ClientId = "Iv1.abc", OwnerKey = state.ProfileKey.ToUpperInvariant() };
        Assert.True(state.StillAllowed(ownerCheckCfg, offline: true));
    }

    [Fact]
    public void LoginConfig_MicrosoftDomainRule_RequiresSpecificTenant()
    {
        var multiOrg = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "app-id",
            Tenant = "organizations",
            AllowedAccounts = { "@contoso.com" },
        };
        Assert.NotNull(multiOrg.Validate());

        var multiCommon = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "app-id",
            Tenant = "common",
            AllowedAccounts = { "@contoso.com" },
        };
        Assert.NotNull(multiCommon.Validate());

        var specificTenant = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "app-id",
            Tenant = "contoso.onmicrosoft.com",
            AllowedAccounts = { "@contoso.com" },
        };
        Assert.Null(specificTenant.Validate());
    }

    [Fact]
    public void DeviceFlow_MicrosoftIsGuest_DetectsAcctAndIdpMismatch()
    {
        static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

        Assert.False(DeviceFlow.MicrosoftIsGuest(J("""{"acct":0,"iss":"https://login.microsoftonline.com/t1/v2.0","idp":"https://login.microsoftonline.com/t1/v2.0"}""")));
        Assert.True(DeviceFlow.MicrosoftIsGuest(J("""{"acct":1}""")));
        Assert.True(DeviceFlow.MicrosoftIsGuest(J("""{"iss":"https://login.microsoftonline.com/t1/v2.0","idp":"https://sts.windows.net/other/"}""")));
    }
}
