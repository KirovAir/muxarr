<p align="center">
  <img src="docs/logo.png" alt="Muxarr" width="120"/>
</p>

<p align="center">
  <a href="https://muxarr.app"><img src="https://img.shields.io/badge/website-muxarr.app-f97316?style=flat-square&labelColor=1f2229" alt="Website"/></a>
  <a href="https://muxarr.app/docs/"><img src="https://img.shields.io/badge/docs-muxarr.app%2Fdocs-f97316?style=flat-square&logo=bookstack&logoColor=white&labelColor=1f2229" alt="Documentation"/></a>
  <a href="https://github.com/KirovAir/muxarr/releases"><img src="https://img.shields.io/github/v/release/KirovAir/muxarr?include_prereleases&sort=semver&style=flat-square&label=version&color=f97316&labelColor=1f2229" alt="Latest release"/></a>
  <a href="https://github.com/KirovAir/muxarr/actions/workflows/build-and-deploy.yml"><img src="https://img.shields.io/github/actions/workflow/status/KirovAir/muxarr/build-and-deploy.yml?branch=master&style=flat-square&label=build&labelColor=1f2229" alt="Build"/></a>
  <a href="https://www.gnu.org/licenses/gpl-3.0"><img src="https://img.shields.io/badge/license-GPLv3-64748b?style=flat-square&labelColor=1f2229" alt="License: GPL v3"/></a>
</p>

<p align="center">
  <a href="https://github.com/KirovAir/muxarr/pkgs/container/muxarr"><img src="https://img.shields.io/badge/ghcr.io-kirovair%2Fmuxarr-2496ed?style=flat-square&logo=docker&logoColor=white&labelColor=1f2229" alt="Docker image"/></a>
  <a href="https://github.com/KirovAir/muxarr/pkgs/container/muxarr"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fgithub.com%2Fipitio%2Fbackage%2Fraw%2Findex%2FKirovAir%2Fmuxarr%2Fmuxarr.json&query=%24.downloads&style=flat-square&label=pulls&logo=docker&logoColor=white&color=2496ed&labelColor=1f2229" alt="Docker pulls"/></a>
  <a href="https://github.com/KirovAir/muxarr/stargazers"><img src="https://img.shields.io/github/stars/KirovAir/muxarr?style=flat-square&label=stars&color=64748b&labelColor=1f2229&logo=github&logoColor=white" alt="GitHub stars"/></a>
</p>

# Muxarr

*Ever had your player pick the wrong audio language, or show 20 subtitle options you'll never use? Most media files ship with far more tracks than you need.*

Muxarr cleans them up by removing unwanted audio and subtitle tracks and standardizing track metadata. It uses **mkvmerge** for MKV files and **ffmpeg** with stream copy for other containers, so tracks are remuxed rather than re-encoded and there is zero quality loss. A 4GB file takes about a minute instead of hours, even on low-end hardware like a NAS or Raspberry Pi.

**Hooks into Sonarr & Radarr** for original language detection and automatic processing - new imports get cleaned up as they arrive.

<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/demo.gif" alt="Muxarr Demo" width="800"/><br/>
  <em>A quick demo of a file being optimized (35.9% reduction)</em>
</p>

### Quick Start

```yaml
services:
  muxarr:
    image: ghcr.io/kirovair/muxarr:latest
    container_name: muxarr
    environment:
      - TZ=Europe/Amsterdam
      - PUID=1000
      - PGID=1000
    volumes:
      - /path/to/appdata:/config
      - /path/to/media:/media
    ports:
      - 8183:8183
    restart: unless-stopped
```

On Unraid, install Muxarr from the Apps tab. On TrueNAS, find it under Apps, Discover Apps.

Upgrading from an older version? See [Upgrading](#upgrading-from-older-versions) before changing your mounts.

## Features

- **Strip unwanted tracks** - remove audio (commentary, foreign dubs) and subtitles (SDH, foreign) without re-encoding, so quality is untouched. A typical 4GB file processes in about a minute depending on disk speed. Cutting spare audio tracks alone often saves 10-30%.
- **Original language detection** - integrates with your *arr stack so foreign films and shows always keep the correct audio track
- **Automatic processing** - webhook support to process new imports as they arrive
- **Per-directory profiles** - different language and track rules for different collections (e.g. anime vs western media)
- **Language priority & track limits** - control track ordering per language, limit tracks per language (e.g. keep only the best English audio track), and choose between best quality or smallest size
- **Fallback languages** - hang a language under another so it is only kept when the one above it is missing. "English subs, but only if the file has no German ones"
- **Regional language variants** - tells VFQ apart from VFF/Truefrench, Latino from Castilian, and more. Reads BCP 47 tags and track names, so "keep Quebec French, drop the France dub" just works
- **Smart metadata fixes** - cleans up encoder tags and codec dumps from track names. Uses mkvpropedit for metadata-only changes (instant, no remux needed)
- **Safe by default** - validates the output file before replacing the original. If anything fails, the original is untouched.
- **Library overview** - full breakdown of codecs, resolutions, and languages across your library

Supports Matroska (`.mkv`, `.webm`) and MP4-family (`.mp4`, `.m4v`). Every setting is explained in the [profiles docs](https://muxarr.app/docs/profiles.html).

<details>
<summary>More screenshots</summary>
<br/>
<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/before.png" alt="Before" width="600"/><br/>
  ⬇️<br/>
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/after.png" alt="After" width="600"/><br/>
  <em>Before and after metadata cleanup</em>
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/filedetails.png" alt="File Details" width="800"/><br/>
  <em>File details with track preview</em>
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/dashboard.png" alt="Dashboard" width="800"/><br/>
  <em>Dashboard</em>
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/settings.png" alt="Profile Settings" width="800"/><br/>
  <em>Profile settings</em>
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/KirovAir/muxarr/master/docs/screenshots/statistics.png" alt="Statistics" width="800"/><br/>
  <em>Statistics</em>
</p>
</details>

## Installation

### Docker Run

```bash
docker run -d \
  --name=muxarr \
  -e TZ=Europe/Amsterdam \
  -e PUID=1000 \
  -e PGID=1000 \
  -p 8183:8183 \
  -v /path/to/appdata:/config \
  -v /path/to/media:/media \
  --restart unless-stopped \
  ghcr.io/kirovair/muxarr:latest
```

### Running without Docker

Muxarr is a plain ASP.NET Core app, so it also runs in a Proxmox LXC, a VM or on a NAS without Docker. There are no prebuilt binaries, so build it yourself. The steps below assume Debian or Ubuntu and a user `media` that can write to your media files.

1. Install `git`, the [.NET 10 SDK](https://dotnet.microsoft.com/download), `mkvtoolnix` and ffmpeg 8.1 or newer. Distro packages of ffmpeg are usually too old; take a static build from [BtbN](https://github.com/BtbN/FFmpeg-Builds/releases) like the Docker image does. `mkvmerge`, `mkvpropedit`, `ffmpeg` and `ffprobe` have to be on the `PATH`.
2. Build it and create a folder for the database:
   ```bash
   git clone https://github.com/KirovAir/muxarr.git
   cd muxarr
   sudo install -d -o "$USER" /opt/muxarr
   dotnet publish Muxarr.Web/Muxarr.Web.csproj -c Release -o /opt/muxarr
   sudo install -d -o media -g media /var/lib/muxarr
   ```
3. Save this as `/etc/systemd/system/muxarr.service` and run `sudo systemctl enable --now muxarr`. The two variables set the database path (without it Muxarr uses `/config/muxarr.db`, the Docker default) and the port. The working directory matters: that is where it looks for `appsettings.json` and `wwwroot`.
   ```ini
   [Unit]
   Description=Muxarr
   After=network.target

   [Service]
   User=media
   WorkingDirectory=/opt/muxarr
   Environment="ConnectionStrings__DefaultConnection=Data Source=/var/lib/muxarr/muxarr.db"
   Environment="ASPNETCORE_HTTP_PORTS=8183"
   ExecStart=/usr/bin/dotnet /opt/muxarr/Muxarr.Web.dll
   Restart=on-failure

   [Install]
   WantedBy=multi-user.target
   ```
4. Open `http://your-ip:8183` and continue with [Setup](#setup).

To update, `git pull`, publish again and `sudo systemctl restart muxarr`. Settings, history and logs all live in `/var/lib/muxarr`; stop the service before copying that folder, SQLite keeps recent writes in the `-wal` file next to the database.

### Upgrading from older versions

Older versions stored the database in `/data`. To upgrade an existing install, point your appdata volume at `/config` instead of `/data` and keep the same host path:

```yaml
    volumes:
      - /path/to/appdata:/config  # was - /path/to/appdata:/data
      - /path/to/media:/media     # keep media mounts exactly as they were
```

Do not move your media mounts. Your profiles and Sonarr/Radarr path mappings reference the old container paths, so `/media` stays `/media`.

Until you do, Muxarr keeps running from `/data` and shows a reminder in the app. Nothing is moved or deleted automatically, so rolling back to an older version only takes pointing the mount at `:/data` again. If your appdata folder is empty (you never mounted one, or you mounted `/config` on an older version that ignored it), the database sits in a Docker volume: stop the container, run `docker cp muxarr:/data/. /path/to/appdata/` before removing it, then mount that folder at `/config`.

## Configuration

### Environment Variables

| Variable | Description | Default |
|---|---|---|
| `TZ` | Timezone | `UTC` |
| `PUID` | User ID for file permissions | `888` |
| `PGID` | Group ID for file permissions | `888` |
| `UMASK` | Permission mask for files Muxarr writes, e.g. `002` for group-writable libraries | `022` |
| `MUXARR__AUTH__RESET` | Set to `true` to remove the login on the next start if you lost the password. Remove it again afterwards | unset |

The container can also be started as a plain user (`user: "1000:1000"` in compose). `PUID` and `PGID` are then ignored, and `/config` has to be writable for that user.

### Volumes

| Path | Description |
|---|---|
| `/config` | Database and configuration |
| `/media` | Media files (any mount path works, use multiple `-v` mounts as needed) |

### Setup

1. Open `http://your-ip:8183` - the setup wizard will guide you through
2. Set a username and password (optional)
3. Connect Sonarr/Radarr for original language detection and webhook automation (optional)
4. Create a profile with your media directories and language rules
5. Scan your library, preview the changes, and queue files for processing

### API

Muxarr has a small API, authenticated with the `X-Api-Key` header. `GET /api/stats` gives library statistics for [Homepage](https://gethomepage.dev/widgets/services/customapi/) and other dashboards, `POST /api/queue` queues every file that needs work (so you can turn off auto-queue and convert from a cron job at night) and `GET /api/conversions` lists conversions so a script can follow them. See Settings > API for examples.

## Built With

- [.NET 10](https://dotnet.microsoft.com/) / Blazor
- [MKVToolNix](https://mkvtoolnix.download/) (mkvmerge, mkvpropedit)
- [FFmpeg](https://ffmpeg.org/) (ffmpeg, ffprobe)

## License

GPL-3.0 - see [LICENSE](LICENSE.md).

Muxarr is not affiliated with Sonarr, Radarr, or any other *arr projects.
