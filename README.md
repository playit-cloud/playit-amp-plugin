# playit.gg for AMP

A CubeCoders AMP plugin for simplified playit.gg tunnel management.

The plugin runs its own `playitd` as a child of AMP. It does not use any playit agent already installed on the system.

## Requirements

- AMP 2.8.0.10 or newer.
- Linux x64, Linux arm64, or Windows x64.
- An AMP developer licence. Request one for free from [CubeCoders licence manager](https://manage.cubecoders.com/).

## 1. Enable developer mode

AMP only loads plugins signed by CubeCoders, and this one isn't yet. The developer licence lets AMP load it. Add it to
Application Deployment Service (ADS) using the commands below, then your normal licence again so both stay active:

```sh
sudo -u amp ampinstmgr --StopInstance ADS01
sudo -u amp ampinstmgr --ReactivateInstance ADS01 <developer-key>
sudo -u amp ampinstmgr --ReactivateInstance ADS01 <your-licence-key>
sudo -u amp ampinstmgr --StartInstance ADS01
```

`ADS01` is AMP's main instance. `sudo -u amp ampinstmgr --ShowInstancesTable` lists yours. On Windows, run the same
commands without `sudo -u amp`.

## 2. Install

On Linux:

```sh
curl -fsSL https://github.com/playit-cloud/playit-amp-plugin/releases/latest/download/install.sh | sudo -u amp -H bash
```

This restarts the AMP panel. Game servers keep running. Re-running this command can update the plugin.

On Windows, follow the "Manual install" instructions.

## 3. Use

1. On playit.gg, open [Link Application](https://playit.gg/account/agents/link) to get a link code. A code works
   once and expires after 30 minutes.
2. In AMP, choose **playit.gg** in the left menu, enter the code, and choose **Connect**.
3. Approve the agent on playit.gg within 24 hours. The plugin's page links to the approval.

The plugin creates a tunnel for each game port of each instance. A tunnel gets a public address after you approve it on
playit.gg: choose **Add Tunnel** on its row.

An install connected with an earlier version of the plugin stays connected. It needs no code.

Super admins can use it right away. Give other roles `Playit.Tunnel.View` or `Playit.Tunnel.Manage` under Role
Management. Manage also lets them change Geyser's config, move a Bedrock server's UDP ports, and restart those servers.

## Manual install

On linux perform these commands as the amp user, `sudo -u amp -i`

1. Stop ADS: `ampinstmgr --StopInstance ADS01`
2. Unzip `PlayitPlugin-<version>.zip` into the ADS instance's `Plugins` folder:
   - Linux: `~/.ampdata/instances/ADS01/Plugins/PlayitPlugin/`
   - Windows: `%LOCALAPPDATA%\CubeCoders\AMP\Instances\ADS01\Plugins\PlayitPlugin\`

   You should have `Plugins/PlayitPlugin/PlayitPlugin.dll` and `Plugins/PlayitPlugin/WebRoot/Plugin.js`.

3. Add the plugin to `AMP.LoadPlugins` in the ADS instance's `AMPConfig.conf` (`~/.ampdata/instances/ADS01/AMPConfig.conf` or `%LOCALAPPDATA%\CubeCoders\AMP\Instances\ADS01\AMPConfig.conf`), keeping any other plugins already listed:

   ```
   AMP.LoadPlugins=["PlayitPlugin"]
   ```

4. Start ADS: `ampinstmgr --StartInstance ADS01`. The log shows `Loaded PlayitPlugin by playit.gg`.

# Development

## Building

With a local .NET 10 SDK:
- Run `scripts/build.sh` once to create `lib/`
- Then to build `dotnet build src/PlayitPlugin`
