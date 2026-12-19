# Jellyfin Profanity Filter Plugin

A Jellyfin server plugin that mutes, bleeps, skips, and censors profanity during playback.

> **Important:** Earlier versions of this repository were TypeScript/Node.js and could not be installed by Jellyfin. Jellyfin only loads .NET assemblies. The installable plugin now lives in `Jellyfin.Plugin.ProfanityFilter/`, and the zips referenced by `manifest.json` are in `dist/`.

## Features

### Per-user filter state

Each user chooses what happens when a filtered word is spoken:

| State | Behavior |
| --- | --- |
| **Off** | No playback action. |
| **Mute** | Pauses playback until the filtered subtitle cue ends, then resumes. |
| **Bleep** | Sends a Jellyfin mute command for the length of the cue, then unmutes. |
| **Skip** | Seeks past the filtered cue. |

### Per-user word list

Every user gets a default word list that includes `god damn` variants (`god damn`, `goddamn`, `goddamnit`, `g#d d@mn`, `god d##n`, etc.), along with common profanity and obfuscations like `f#ck`, `sh*t`, and `a$$hole`.

Users can edit the list and remove any default word they do not want filtered. Each user's list is stored separately on the server.

### Per-user subtitle filtering

| State | Behavior |
| --- | --- |
| **Off** | Subtitles are delivered unchanged. |
| **Obfuscate** | Filtered words are replaced with asterisks in text subtitle streams. |
| **Remove** | Filtered words are deleted from text subtitle streams. |

Subtitle rewriting happens when Jellyfin serves SRT/VTT/SSA subtitles to that user. It does not modify files on disk and does not affect other users.

### Admin AI companion settings

Administrators configure the optional AI companion in the plugin's server settings page:

- Enable/disable the AI companion
- Base URL
- API key (sent as `X-Api-Key`)
- Model name
- Request timeout
- Whether to fall back to local word matching if AI is unavailable

The companion should accept `POST {baseUrl}/api/filter`:

```json
{
  "text": "the subtitle cue",
  "confidenceThreshold": 0.5,
  "model": "tinyllama"
}
```

and return:

```json
{
  "isProfane": true,
  "confidence": 0.95,
  "detectedWords": ["f#ck"]
}
```

If the service is disabled or unavailable, the built-in word matcher is used (unless fallback is turned off).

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

## Where users change their settings

Jellyfin plugin configuration pages are admin-only and stock clients have no built-in user plugin settings page. This plugin therefore serves a user page directly:

```text
/web/ProfanityFilterSettings
```

Each user should open that link while signed in to the Jellyfin web app. The page calls a user-scoped API and only reads/writes that user's own settings.

Admins can find the same link at the bottom of **Dashboard → Plugins → Profanity Filter**.

## Configuration storage

- Admin settings: Jellyfin's standard plugin configuration.
- User settings: `plugins/configurations/Jellyfin.Plugin.ProfanityFilter/{userId}/settings.json`.
- Changing a user's settings applies to the next cue/playback session. Subtitle changes apply to newly served subtitle streams.

## Project layout

```text
Jellyfin.Plugin.ProfanityFilter/
├── Configuration/
│   ├── PluginConfiguration.cs          # Admin/server settings
│   ├── UserSettings.cs                 # Per-user model and defaults
│   ├── UserSettingsStore.cs            # Per-user JSON storage
│   ├── configPage.html                 # Admin page
│   └── userSettingsPage.html           # User page
├── Controllers/
│   ├── UserSettingsController.cs       # User-scoped REST API
│   └── UserSettingsPageController.cs   # /web/ProfanityFilterSettings
├── Filtering/
│   ├── ProfanityDetector.cs
│   ├── FilterWorker.cs
│   ├── FilteringSubtitleEncoder.cs     # Per-user subtitle rewriting
│   ├── SubtitleFilter.cs
│   ├── SubtitleCue.cs
│   └── SubtitleParser.cs
├── Plugin.cs
├── PluginServiceRegistrator.cs
└── Jellyfin.Plugin.ProfanityFilter.csproj
dist/                      # distributable zips referenced by manifest.json
build-plugin.sh            # rebuild script
manifest.json              # Jellyfin repository manifest
```

## Known limitation

Playback actions are driven by timed SRT/VTT cues. Media without a local text subtitle track will not trigger mute/bleep/skip. The plugin does not capture or transcode raw audio itself.

## Troubleshooting

- **Plugin is not listed**: confirm the repository URL is added under Dashboard → Plugins → Repositories.
- **Install fails with a checksum error**: the ZIP in `dist/` does not match `manifest.json`. Rebuild with `./build-plugin.sh` and update the checksums.
- **Nothing is filtered**: verify the media has a local `.srt` or `.vtt` subtitle file, the plugin is enabled, and the user's filter state is not **Off**. Check Jellyfin logs for `Profanity detected` messages.
- **User page shows a login/token error**: open `/web/ProfanityFilterSettings` from inside the Jellyfin web app while logged in.
- **Subtitles do not appear changed**: hard-refresh the client or restart playback so it requests a fresh subtitle stream.

## License

MIT License. See `LICENSE` for details.
