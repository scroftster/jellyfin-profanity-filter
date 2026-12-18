# Jellyfin Profanity Filter Plugin

A Jellyfin server plugin that mutes or skips profanity during playback.

> **Important:** Earlier versions of this repository were TypeScript/Node.js and could not be installed by Jellyfin. Jellyfin only loads .NET assemblies. The installable plugin now lives in `Jellyfin.Plugin.ProfanityFilter/`, and the zips referenced by `manifest.json` are in `dist/`.

## How it works

The plugin watches active Jellyfin playback sessions. For the item currently playing, it locates a local SRT or WebVTT subtitle file, parses its timed cues, and checks each cue that is on screen.

When a cue contains a filtered word:

- **Mute** pauses playback until the cue ends, then resumes.
- **Skip** seeks past the cue.
- **Both** pauses for the cue, seeks past it, then resumes.

Detection uses a built-in word matcher by default. It understands obfuscations such as `f#ck`, `f*ck`, `sh*t`, and `a$$hole`. You can add your own words or patterns in the plugin settings.

If you already run a separate classifier, set **External AI service URL** in the plugin settings. The plugin will POST to `{url}/api/filter` with:

```json
{
  "text": "the subtitle cue",
  "confidenceThreshold": 0.5
}
```

and expects:

```json
{
  "isProfane": true,
  "confidence": 0.95,
  "detectedWords": ["f#ck"]
}
```

If the service is unavailable, the plugin falls back to the built-in matcher.

### Current limitation

Filtering is subtitle-based. The plugin does not capture or transcode raw audio itself; it needs an SRT/VTT subtitle track for the media being played. Audio-stream Whisper transcription is not bundled in this .NET plugin.

## Installation

### From the Jellyfin plugin catalog

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and add:

   ```text
   https://raw.githubusercontent.com/scroftster/jellyfin-profanity-filter/main/manifest.json
   ```

2. Open the **Catalog** tab, find **Profanity Filter**, and click **Install**.
3. Restart Jellyfin when prompted, then enable the plugin under **Dashboard → Plugins**.

The manifest provides two builds:

| Build | Target ABI | Server |
| --- | --- | --- |
| `Jellyfin.Plugin.ProfanityFilter-12.0.0.0.zip` | `12.0.0.0` | Jellyfin 12.x |
| `Jellyfin.Plugin.ProfanityFilter-10.11.0.0.zip` | `10.11.0.0` | Jellyfin 10.11.x |

Jellyfin selects the compatible build automatically.

### Build from source

Requires the .NET 10 SDK.

```bash
./build-plugin.sh
```

This rebuilds the DLLs, refreshes the two zips in `dist/`, and prints their MD5 checksums. If the DLLs change, update the `checksum` values in `manifest.json` before pushing.

## Configuration

Open **Dashboard → Plugins → Profanity Filter**.

| Setting | Description | Default |
| --- | --- | --- |
| Enable profanity filtering | Turns the filter on or off | `true` |
| Confidence threshold | Minimum confidence before acting | `0.5` |
| Action on detection | Mute, Skip, or Both | `Both` |
| Words to filter | One word or pattern per line; commas also work | common profanity list |
| External AI service URL | Optional classifier base URL; blank uses the built-in matcher | blank |
| Skip padding (ms) | Extra milliseconds added after a skipped cue | `250` |

## Project layout

```text
Jellyfin.Plugin.ProfanityFilter/
├── Configuration/
│   ├── PluginConfiguration.cs
│   └── configPage.html
├── Filtering/
│   ├── ProfanityDetector.cs
│   ├── FilterWorker.cs
│   ├── SubtitleCue.cs
│   └── SubtitleParser.cs
├── Plugin.cs
├── PluginServiceRegistrator.cs
└── Jellyfin.Plugin.ProfanityFilter.csproj
dist/                      # distributable zips referenced by manifest.json
build-plugin.sh            # rebuild script
manifest.json              # Jellyfin repository manifest
```

## Troubleshooting

- **Plugin is not listed**: confirm the repository URL is added under Dashboard → Plugins → Repositories.
- **Install fails with a checksum error**: the ZIP in `dist/` does not match `manifest.json`. Rebuild with `./build-plugin.sh` and update the checksums.
- **Nothing is filtered**: verify the media has a local `.srt` or `.vtt` subtitle file and that the plugin is enabled. Check Jellyfin logs for `Profanity detected` or `Profanity filter scan failed` messages.

## License

MIT License. See `LICENSE` for details.
