# R3Config

R3Config is a free, open-source Windows companion for RPCS3, offering per-game settings recommendations, Game / Canary / Artemis patches, compatibility checks and automatic backups.

**[Download](https://github.com/HAKAMIQ/R3Config/releases/latest)** — Extract the portable ZIP and run `R3Config.exe`. No installation required.

**[Wiki](https://github.com/HAKAMIQ/R3Config/wiki)** — User guides and troubleshooting in English and Arabic.

## How to Use

1. Close RPCS3, click **Browse**, select `rpcs3.exe`, then click **Analyze RPCS3 data**.
2. Select a game and apply the desired settings or patches.
3. Click **Play Game** to launch the game with your changes applied.
4. After playing, close RPCS3 and click **Analyze RPCS3 data** again to update patch compatibility and diagnostics.

## Requirements

- Windows 10 or 11 (x64).
- RPCS3 installed locally.
- No additional .NET installation required.

The application is not digitally signed. If Windows SmartScreen displays a warning, verify the ZIP against the published SHA-256 checksum before continuing.

## Safety

Game files and the official `patch.yml` are never modified. Patches are applied only after selection and verification of the game serial, version and executable hash. Existing files are backed up before every change and can be restored.

## Build

```cmd
.\Script\RelTest.cmd -Configuration Release
.\Script\PortPub.cmd -Rpcs3Path "C:\path\to\rpcs3"
```

See [Build.md](docs/Build.md) for developer instructions.

## License

Copyright © 2026 HAKAMIQ.

Licensed under the [GNU GPL v3 or later](LICENSE). See [Third-Party Notices](THIRD-PARTY-NOTICES.md) for bundled materials.

R3Config is not affiliated with RPCS3 and does not include RPCS3, PlayStation firmware or games.
