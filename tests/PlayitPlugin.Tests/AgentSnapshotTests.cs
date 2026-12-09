using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public class AgentSnapshotTests
    {
        private static readonly Guid Allocated = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly Guid Pending = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly Guid DisabledByUser = Guid.Parse("33333333-3333-3333-3333-333333333333");
        private static readonly Guid RunDataOnly = Guid.Parse("44444444-4444-4444-4444-444444444444");
        private static readonly Guid Waiting = Guid.Parse("55555555-5555-5555-5555-555555555555");
        private static readonly Guid NetherNet = Guid.Parse("66666666-6666-6666-6666-666666666666");
        private static readonly Guid AgentOverLimit = Guid.Parse("77777777-7777-7777-7777-777777777777");

        /* shaped like api2's AgentRunDataV1 */
        private const string RunData = """
            {
              "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
              "tunnels": [
                { "id": "11111111-1111-1111-1111-111111111111", "internal_id": 1, "name": "Survival", "display_address": "survival.gl.joinmc.link",
                  "port_type": "tcp", "port_count": 1, "tunnel_type": "minecraft-java", "tunnel_type_display": "Minecraft Java",
                  "agent_config": { "fields": [ { "name": "local_port", "value": "25565" } ] }, "disabled_reason": null },
                { "id": "44444444-4444-4444-4444-444444444444", "internal_id": 4, "name": "Valheim", "display_address": "v.ply.gg:41000",
                  "port_type": "udp", "port_count": 2, "tunnel_type": "valheim", "tunnel_type_display": "Valheim",
                  "agent_config": { "fields": [ { "name": "local_port", "value": "2456" }, { "name": "amp_id", "value": "c6b22539663f40d4959773533fb2625e/GenericModule.App.Ports.$GamePort" } ] }, "disabled_reason": null },
                { "id": "66666666-6666-6666-6666-666666666666", "internal_id": 6, "name": "Geyser", "display_address": "geyser.ply.gg:51234",
                  "port_type": "udp", "port_count": 1, "tunnel_type": "nethernet", "tunnel_type_display": "NetherNet",
                  "agent_config": { "fields": [ { "name": "local_port", "value": "19156" } ] }, "disabled_reason": null }
              ],
              "pending": [
                { "id": "22222222-2222-2222-2222-222222222222", "name": "Palworld", "tunnel_type": "palworld", "tunnel_type_display": "Palworld",
                  "port_type": "udp", "port_count": 1, "status_msg": "account over port limit" },
                { "id": "55555555-5555-5555-5555-555555555555", "name": "Factorio", "tunnel_type": "factorio", "tunnel_type_display": "Factorio",
                  "port_type": "udp", "port_count": 1, "status_msg": "pending" }
              ],
              "notices": [ { "priority": "High", "message": "Verify your email", "resolve_link": "https://playit.gg/account" } ],
              "permissions": { "is_self_managed": true, "has_premium": false, "account_status": "email-not-verified" }
            }
            """;

        /* shaped like api2's AccountTunnelsV1, trimmed to the fields the plugin reads */
        private const string TunnelList = """
            {
              "tunnels": [
                { "id": "11111111-1111-1111-1111-111111111111", "name": "Survival", "tunnel_type": "minecraft-java", "port_type": "tcp", "port_count": 1,
                  "user_enabled": true, "offline_reasons": null, "public_allocations": [ { "type": "PortAllocation", "details": { "alloc_id": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", "ip_hostname": "x.ply.gg", "auto_domain": "survival.gl.joinmc.link", "ip": "147.185.221.1", "port": 45678, "port_count": 1, "port_type": "tcp" } } ],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_ip", "value": "127.0.0.1" }, { "name": "local_port", "value": "25565" }, { "name": "amp_id", "value": "5a3733d8cfdf47b781a403bc6df7cd47/MinecraftModule.Minecraft.PortNumber" } ] } } } },
                { "id": "22222222-2222-2222-2222-222222222222", "name": "Palworld", "tunnel_type": "palworld", "port_type": "udp", "port_count": 1,
                  "user_enabled": true, "offline_reasons": [ "PublicAllocationPending" ], "public_allocations": [],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_port", "value": "8211" } ] } } } },
                { "id": "33333333-3333-3333-3333-333333333333", "name": "Off", "tunnel_type": null, "port_type": "both", "port_count": 1,
                  "user_enabled": false, "offline_reasons": [ "TunnelDisabledByUser" ], "public_allocations": [],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_port", "value": "7777" } ] } } } },
                { "id": "55555555-5555-5555-5555-555555555555", "name": "Factorio", "tunnel_type": "factorio", "port_type": "udp", "port_count": 1,
                  "user_enabled": true, "offline_reasons": [ "PublicAllocationPending" ], "public_allocations": [],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_port", "value": "34197" } ] } } } },
                { "id": "66666666-6666-6666-6666-666666666666", "name": "Geyser", "tunnel_type": "nethernet", "port_type": "udp", "port_count": 1,
                  "user_enabled": true, "offline_reasons": null, "nethernet_token": "pnx1.6.c2VjcmV0",
                  "public_allocations": [],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_port", "value": "19156" } ] } } } },
                { "id": "77777777-7777-7777-7777-777777777777", "name": "Terraria", "tunnel_type": null, "port_type": "tcp", "port_count": 1,
                  "user_enabled": true, "offline_reasons": [ "AgentOverLimit" ], "public_allocations": [],
                  "origin": { "type": "agent", "details": { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "config_data": { "fields": [ { "name": "local_port", "value": "7777" } ] } } } }
              ]
            }
            """;

        [Fact]
        public void CombinesRunDataAndTunnelList()
        {
            var snapshot = Snapshot();

            Assert.True(snapshot.IsSelfManaged);
            Assert.False(snapshot.HasPremium);
            Assert.Equal("email-not-verified", snapshot.AccountStatus);
            Assert.Equal("Verify your email", Assert.Single(snapshot.Notices).Message);

            /* allocated: playit leaves Java's port out of the address, so it comes from the allocation */
            var allocated = Tunnel(snapshot, Allocated);
            Assert.Equal(("survival.gl.joinmc.link:45678", 25565, (string?)null), (allocated.Address, allocated.LocalPort, allocated.Problem));

            /* pending: only the list knows its local port, rundata knows why it is waiting */
            var pending = Tunnel(snapshot, Pending);
            Assert.Equal((null, 8211, "account over port limit"), (pending.Address, pending.LocalPort, pending.Problem));

            /* waiting for an address is the normal state of a new tunnel, not a problem */
            Assert.Equal((null, (string?)null), (Tunnel(snapshot, Waiting).Address, Tunnel(snapshot, Waiting).Problem));

            /* disabled on playit.gg */
            Assert.Equal("Disabled on playit.gg", Tunnel(snapshot, DisabledByUser).Problem);

            /* offline reason */
            Assert.Equal("Too many agents assigned to account", Tunnel(snapshot, AgentOverLimit).Problem);

            /* NetherNet: players join on Bedrock's default port, so the address has none, and the token is kept for Geyser */
            var nethernet = Tunnel(snapshot, NetherNet);
            Assert.Equal(("geyser.ply.gg", "pnx1.6.c2VjcmV0"), (nethernet.Address, nethernet.NetherNetToken));

            /* a game's default port is left out, any other port is shown */
            Assert.Equal("a.joinmc.link", AgentSnapshot.PublicAddress("minecraft-java", "a.joinmc.link", 25565));
            Assert.Equal("b.ply.gg", AgentSnapshot.PublicAddress("minecraft-bedrock", "b.ply.gg:19132", null));
            Assert.Equal("d.ply.gg", AgentSnapshot.PublicAddress("nethernet-with-signaling", "d.ply.gg:51235", null));
            Assert.Equal("c.ply.gg:8211", AgentSnapshot.PublicAddress("palworld", "c.ply.gg:8211", null));
            Assert.Equal("[2001:db8::1]:41000", AgentSnapshot.PublicAddress("minecraft-java", "[2001:db8::1]:41000", null));

            /* created between the two requests: still shown from rundata alone */
            var late = Tunnel(snapshot, RunDataOnly);
            Assert.Equal(("v.ply.gg:41000", 2456, 2), (late.Address, late.LocalPort, late.PortCount));
        }

        [Fact]
        public void ReadsTheAmpPortEachTunnelWasCreatedFor()
        {
            var snapshot = Snapshot();

            /* from the tunnel list's config */
            Assert.Equal("5a3733d8cfdf47b781a403bc6df7cd47/MinecraftModule.Minecraft.PortNumber", Tunnel(snapshot, Allocated).AmpId);

            /* from rundata, for a tunnel the list doesn't have yet */
            Assert.Equal("c6b22539663f40d4959773533fb2625e/GenericModule.App.Ports.$GamePort", Tunnel(snapshot, RunDataOnly).AmpId);

            /* a tunnel made without the plugin belongs to no AMP port */
            Assert.Null(Tunnel(snapshot, Pending).AmpId);
        }

        [Fact]
        public void ChangedApiFailsTheReadInsteadOfDroppingTunnels()
        {
            /* a tunnel without port_type would otherwise vanish, and its row would offer to create it again */
            var withoutPortType = JsonNode.Parse(TunnelList)!;
            withoutPortType["tunnels"]![0]!.AsObject().Remove("port_type");
            var missing = Assert.Throws<PlayitApiException>(() => AgentSnapshot.FromApi(Element(RunData), Element(withoutPortType)));
            Assert.Equal(PlayitApiErrorKind.UnexpectedResponse, missing.Kind);

            /* null where api2 always sends a value */
            var nullName = JsonNode.Parse(RunData)!;
            nullName["tunnels"]![0]!["name"] = null;
            Assert.Throws<PlayitApiException>(() => AgentSnapshot.FromApi(Element(nullName), Element(TunnelList)));
        }

        [Fact]
        public void PremiumFixesLimitProblemsOnFreeAccountsOnly()
        {
            /* free account: limits Premium raises link to the upgrade page */
            var free = Snapshot();
            Assert.True(Tunnel(free, Pending).PremiumFixesProblem);
            Assert.True(Tunnel(free, AgentOverLimit).PremiumFixesProblem);

            /* free account: problems Premium doesn't fix */
            Assert.False(Tunnel(free, DisabledByUser).PremiumFixesProblem);
            Assert.False(Tunnel(free, Allocated).PremiumFixesProblem);

            /* Premium account: nothing to upgrade to */
            var premium = Snapshot(hasPremium: true);
            Assert.False(Tunnel(premium, Pending).PremiumFixesProblem);
            Assert.False(Tunnel(premium, AgentOverLimit).PremiumFixesProblem);
        }

        private static AgentSnapshot Snapshot(bool hasPremium = false)
        {
            var runData = hasPremium ? RunData.Replace("\"has_premium\": false", "\"has_premium\": true") : RunData;
            return AgentSnapshot.FromApi(Element(runData), Element(TunnelList));
        }

        private static JsonElement Element(string json)
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }

        private static JsonElement Element(JsonNode json)
        {
            return JsonSerializer.SerializeToElement(json);
        }

        private static PlayitTunnel Tunnel(AgentSnapshot snapshot, Guid id)
        {
            return snapshot.Tunnels.Single(t => t.Id == id);
        }
    }
}
