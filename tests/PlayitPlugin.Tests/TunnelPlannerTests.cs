using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public class TunnelPlannerTests
    {
        [Fact]
        public void GamesGetTheTunnelsTheyNeed()
        {
            /* Bedrock Dedicated Server as AMP's template lays it out: one row, with signaling and gameplay on the IPv4 port */
            var bedrock = Instance("Minecraft Bedrock",
                Generic("ServerPortv4", "Server IPv4 Port", PortType.Both, 19133),
                Generic("ServerPortv6", "Server IPv6 Port", PortType.Udp, 19154),
                Generic("UDPTransportPort", "NetherNet UDP Transport Ports", PortType.Udp, 19134, count: 20),
                Generic("DebuggerPort", "Debugger Port", PortType.Udp, 19155));
            Assert.Equal([("nethernet-with-signaling", 19133, 1)], Summary(bedrock));

            /* Terraria is TCP, which the terraria type makes free */
            Assert.Equal([("terraria", 7777, 1)], Summary(Instance("Terraria", Generic("ApplicationPort1", "Main Game Port", PortType.Tcp, 7777))));

            /* Garry's Mod's main port is named for RCON too, but it is the game port */
            var gmod = Instance("Garry's Mod (64 Bit)",
                Generic("ServerPort", "Game and RCON Port", PortType.Both, 27015),
                Generic("SourceTVPort", "SourceTV Port", PortType.Udp, 27020));
            Assert.Equal([("garrys-mod", 27015, 1)], Summary(gmod));

            /* Valheim's two-port type covers the query port AMP keeps right after the game port */
            var valheim = Instance("Valheim",
                Generic("ApplicationPort1", "Game Port", PortType.Udp, 2456),
                Generic("ApplicationPort2", "Steam Query Port", PortType.Udp, 2457));
            Assert.Equal([("valheim", 2456, 2)], Summary(valheim));

            /* AMP's own Minecraft module */
            var java = Instance("Minecraft", Port("Minecraft", "MinecraftModule.Minecraft.PortNumber", "Game Port", PortType.Both, 25565));
            Assert.Equal([("minecraft-java", 25565, 1)], Summary(java));
        }

        [Fact]
        public void GameWithPortsMovedApartGetsRawTunnels()
        {
            /* Project Zomboid's type forwards two consecutive ports, but this instance's direct port isn't next to the Steam port */
            var zomboid = Instance("Project Zomboid",
                Generic("ApplicationPort1", "Steam Port", PortType.Udp, 16261),
                Generic("ApplicationPort2", "Direct Port", PortType.Udp, 16300),
                Generic("RemoteAdminPort", "RCON Port", PortType.Tcp, 27015));

            Assert.Equal([(null, 16261, 1), (null, 16300, 1)], Summary(zomboid));
        }

        [Fact]
        public void UnknownAppsGetARawTunnelPerPortExceptAdminPorts()
        {
            var plans = TunnelPlanner.Plan(Instance("Some Game",
                Generic("GamePort", "Game Port", PortType.Udp, 9000),
                Generic("QueryPort", "Query Port", PortType.Udp, 9001, count: 3),
                Generic("RCONPort", "RCON Port", PortType.Tcp, 9100),
                Generic("RESTAPIPort", "REST API Port", PortType.Tcp, 9101)));

            Assert.Equal([(null, 9000, 1), (null, 9001, 3)], Summary(plans));
            Assert.Equal(["Survival Game Port", "Survival Query Port"], plans.Select(p => p.Name));
            Assert.All(plans, p => Assert.Equal("Some Game", p.SoftwareDescription));
        }

        [Fact]
        public void UserDefinedPortsStayNextToGameTunnels()
        {
            /* a Java server with Geyser on a port the user added in AMP */
            var plans = TunnelPlanner.Plan(Instance("Minecraft",
                Port("Minecraft", "MinecraftModule.Minecraft.PortNumber", "Game Port", PortType.Both, 25565),
                Port("Minecraft", "port-19132", "Geyser", PortType.Udp, 19132) with { IsUserDefined = true }));

            Assert.Equal([("minecraft-java", 25565, 1), (null, 19132, 1)], Summary(plans));
            Assert.Equal("Survival Geyser", plans[1].Name);
        }

        [Fact]
        public void GeyserGetsANetherNetTunnel()
        {
            /* AMP's Geyser template: AMP passes its port to Geyser */
            var standalone = Instance("Geyser", Generic("ServerPort", "Server Port", PortType.Both, 19156) with { Geyser = GeyserConfig.At("geyser/config.yml", true) });
            var geyserPlan = Assert.Single(TunnelPlanner.Plan(standalone));
            Assert.Equal(("nethernet", 19156, PortType.Udp, "Survival"), (geyserPlan.TunnelType, geyserPlan.LocalPort, geyserPlan.PortType, geyserPlan.Name));
            Assert.NotNull(geyserPlan.Geyser);

            /* the Geyser plugin on a Java server, next to the Java tunnel. The port the user added for it in AMP isn't a second row. */
            var java = TunnelPlanner.Plan(Instance("Minecraft",
                Port("Minecraft", "MinecraftModule.Minecraft.PortNumber", "Game Port", PortType.Both, 25565),
                Port("Minecraft", "Geyser.bedrock.port", "Geyser", PortType.Udp, 19132) with { Geyser = GeyserConfig.At("plugins/Geyser-Spigot/config.yml", false) },
                Port("Minecraft", "port-19132", "Bedrock", PortType.Udp, 19132) with { IsUserDefined = true }));
            Assert.Equal([("nethernet", 19132, 1), ("minecraft-java", 25565, 1)], Summary(java));
            Assert.Equal("Survival Bedrock", java[0].Name);
        }

        [Fact]
        public void BedrockDedicatedServerTakesUdpOnTheGamePortAlone()
        {
            var gamePort = Generic("ServerPortv4", "Server IPv4 Port", PortType.Both, 19133);
            BedrockState? StateWith(params GamePort[] pool) => Assert.Single(TunnelPlanner.Plan(Instance("Minecraft Bedrock", [gamePort, .. pool]))).BedrockState;

            /* AMP's template default: a UDP pool after the game port */
            Assert.Equal(BedrockState.NotSetUp, StateWith(Generic("UDPTransportPort", "NetherNet UDP Transport Ports", PortType.Udp, 19134, count: 20)));

            /* a pool that starts on the game port still hands players other ports */
            Assert.Equal(BedrockState.NotSetUp, StateWith(Generic("UDPTransportPort", "NetherNet UDP Transport Ports", PortType.Udp, 19133, count: 20)));

            /* the game port alone */
            Assert.Equal(BedrockState.SetUp, StateWith(Generic("UDPTransportPort", "NetherNet UDP Transport Ports", PortType.Udp, 19133)));

            /* a template from before NetherNet has no pool to move */
            Assert.Equal(BedrockState.NoUdpTransportPorts, StateWith());
        }

        [Fact]
        public void NamesAreAsciiAndLongEnoughForPlayit()
        {
            /* playit rejects non-ASCII names. A name that cleans down to nothing uses AMP's instance name. */
            var japanese = TunnelPlanner.Plan([Generic("GamePort", "Game Port", PortType.Udp, 8211) with { FriendlyName = "パルワールド", AppName = "Palworld" }]);
            Assert.Equal("Palworld01", Assert.Single(japanese).Name);

            /* accents and emoji drop out, and whitespace collapses */
            var accented = TunnelPlanner.Plan([Generic("GamePort", "Game Port", PortType.Udp, 8211) with { FriendlyName = "Café  🎮 Server", AppName = "Palworld" }]);
            Assert.Equal("Caf Server", Assert.Single(accented).Name);
        }

        [Fact]
        public void RequestMatchesApiShape()
        {
            var plan = Assert.Single(TunnelPlanner.Plan(Instance("Minecraft", Port("Minecraft", "MinecraftModule.Minecraft.PortNumber", "Game Port", PortType.Both, 25565))));

            /* mirrors api2's ReqTunnelsCreateV1 serde tags: protocol is type/details, origin is type/data. amp_id is the row's key. */
            var expected = JsonNode.Parse("""
                {
                  "name": "Survival",
                  "protocol": { "type": "tunnel-type", "details": "minecraft-java" },
                  "origin": {
                    "type": "agent",
                    "data": {
                      "agent_id": null,
                      "config": { "fields": [
                        { "name": "local_ip", "value": "127.0.0.1" },
                        { "name": "local_port", "value": "25565" },
                        { "name": "amp_id", "value": "0f2c9e1e7a8e4ad29bfa40b3f3a6f0c1/MinecraftModule.Minecraft.PortNumber" }
                      ] }
                    }
                  },
                  "endpoint": { "type": "region", "details": { "region": "global", "port": null } },
                  "enabled": true
                }
                """);
            var json = JsonNode.Parse(PlayitJson.Write(plan.ToRequest()));
            Assert.True(JsonNode.DeepEquals(expected, json), json!.ToJsonString());

            /* a server that expects PROXY protocol gets it from its tunnel */
            var proxied = Assert.Single(TunnelPlanner.Plan(Instance("Minecraft", Port("Minecraft", "MinecraftModule.Minecraft.PortNumber", "Game Port", PortType.Both, 25565) with { ProxyProtocol = true })));
            var fields = JsonNode.Parse(PlayitJson.Write(proxied.ToRequest()))!["origin"]!["data"]!["config"]!["fields"]!.AsArray();
            Assert.Contains(fields, f => f!["name"]!.GetValue<string>() == "proxy_protocol" && f["value"]!.GetValue<string>() == "proxy-protocol-v2");
        }

        private static List<(string? Type, int Port, int Count)> Summary(IEnumerable<GamePort> ports)
        {
            return Summary(TunnelPlanner.Plan(ports));
        }

        private static List<(string? Type, int Port, int Count)> Summary(IReadOnlyList<TunnelPlan> plans)
        {
            return plans.Select(p => (p.TunnelType, p.LocalPort, p.PortCount)).ToList();
        }

        private static GamePort[] Instance(string app, params GamePort[] ports)
        {
            return ports.Select(p => p with { AppName = app }).ToArray();
        }

        private static GamePort Generic(string reference, string name, PortType protocol, int port, int count = 1)
        {
            return Port("GenericModule", $"GenericModule.App.Ports.${reference}", name, protocol, port, count);
        }

        private static GamePort Port(string module, string node, string name, PortType protocol, int port, int count = 1)
        {
            return new GamePort
            {
                InstanceId = Guid.Parse("0f2c9e1e-7a8e-4ad2-9bfa-40b3f3a6f0c1"),
                InstanceName = "Palworld01",
                FriendlyName = "Survival",
                Module = module,
                AppName = "",
                Node = node,
                Name = name,
                Protocol = protocol,
                Port = port,
                Count = count,
                LocalIp = "127.0.0.1",
            };
        }
    }
}
