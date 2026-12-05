# FunscriptToolbox in Docker

An easy way to run the subtitles creation of FunscriptToolbox (`subtitles.create`, with its web page) without installing it:
everything it needs is in the image (the application, .NET) or downloaded by it on the first start (ffmpeg, Whisper).
You only give it **one folder**: your root folder, where the configuration and your videos are.

It runs a little slower than the Windows version (mostly the scan of the videos, and on Windows / macOS: the access to your folder).

## What you need

- Docker: [Docker Desktop](https://www.docker.com/products/docker-desktop/) (Windows, macOS) or Docker Engine (Linux).
- A folder for your subtitles work, ex. `C:\FSTB-CreateSubtitles2025` or `/home/me/FSTB-CreateSubtitles2025`.
  It can be empty: the configuration and the workflow folders are created there on the first start.

## Start it

### With Docker Compose (recommended)

1. Download [docker-compose.yml](docker-compose.yml) into a folder of your choice.
2. Open it and change the line marked `[TO CHANGE]`: put the path of your folder before `:/work`, ex.
   `- C:/FSTB-CreateSubtitles2025:/work` or `- /home/me/FSTB-CreateSubtitles2025:/work`.
3. In that folder, run:
   ```
   docker compose up -d
   ```
4. Open **http://localhost:5055/** in your browser.

### Or with a single command

```
docker run -d --name funscripttoolbox --init -t --restart unless-stopped -p 5055:5055 -e FSTB_EXTRA_ARGS=--appupdate -v "C:/FSTB-CreateSubtitles2025:/work" -v fstb-data:/fstb ghcr.io/zalunda/funscripttoolbox:latest
```

## The first start

- The configuration files (`_FSTB-SubtitleGenerator.config`, ...) and the workflow folders (`Staging`, `ManualHQWorkflow`, ...)
  are created in your folder, with `_FSTB-SubtitleGenerator.installation.json` (the list of what was installed).
- ffmpeg is downloaded (once, about 350 MB on disk).
- Then the web page guides you: **Next step** says what to do (where to put a video, the API keys, the download of Whisper, ...).

Put your videos in a workflow folder of your folder (ex. `Staging`), then click **Rescan** on the web page.

A configuration file you change yourself (not in the **Config** tab of the page): click **Rescan**, then **Reload all**. With Docker Desktop
on Windows, the container is not told when a file of your folder changes.

## Where things are

| What | Where |
|---|---|
| Your videos, the configuration, the subtitles created | Your folder (in the container: `/work`) |
| ffmpeg, Whisper, the data of the application | The Docker volume `fstb-data` (in the container: `/fstb`) |

The volume is kept when the image is updated. To download ffmpeg / Whisper again: stop the container, then `docker volume rm fstb-data`.

On Linux, the application runs as the owner of your folder: the files it creates there are yours.

## Update

With `--appupdate` (in `FSTB_EXTRA_ARGS`, see [More options](#more-options)), the web page shows **⬆ &lt;version&gt;** when a new
version is out (looked for at the start, then every day). It's not installed from the page: update the image.

```
docker compose pull
docker compose up -d
```

(with the single command: `docker pull ghcr.io/zalunda/funscripttoolbox:latest`, `docker rm -f funscripttoolbox`, then the `docker run` command again)

At the start of a new version, its configuration files replace the ones in your folder (`_FSTB-SubtitleGenerator.config` and the
`_FSTB-SubtitleGenerator.override.config` of each workflow folder): the old ones are kept next to them, as `.bak-<date>-<time>`.
- Your own changes: in a `_FSTB-SubtitleGenerator.override.user.config` (what the **Config** tab of the web page writes): never
  replaced. A change made by hand in another file is in its `.bak-...` (the log says which ones): move it to a `.override.user.config`.
- Your own workflow: in a folder with another name (ex. a copy of `ManualHQWorkflow` renamed): never replaced either.
- A workflow folder you deleted is not created again (to get it back: remove its line in `_FSTB-SubtitleGenerator.installation.json`).

To test a version not released yet: `ghcr.io/zalunda/funscripttoolbox:edge` instead of `:latest` (the last test build, can be broken).

## Stop

`docker compose down` (or `docker stop funscripttoolbox`). It stops at once: the work already done is kept, a step stopped in
the middle is done again on the next start.

## An NVIDIA graphic card

Without it, everything works, but Whisper (the transcription on your computer) is much slower.

1. Install the [NVIDIA Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html)
   (Docker Desktop on Windows: already included, with a recent NVIDIA driver).
2. In `docker-compose.yml`, remove the `#` in front of `runtime: nvidia` (or add `--gpus all` to the `docker run` command).
3. On the web page, choose `nvidia` for *What decodes the videos?*.

AMD / Intel graphic cards are not used in Docker.

## More options

`FSTB_EXTRA_ARGS` in `docker-compose.yml` (or `-e FSTB_EXTRA_ARGS=...` with `docker run`): more options for the application,
separated by spaces (see `subtitles.create --help`; an option can't contain a space). By default: `--appupdate` (the page says when
a new version is out); remove it to never look for one. Then `docker compose up -d` again.

## Other commands

The other commands of FunscriptToolbox can be run on the files of your folder (paths relative to your folder), ex.:

```
docker compose run --rm funscripttoolbox as.cfs -i "Staging/my-scene.srt" -o "Staging/my-scene.mp4"
```

## Limits

- No *Open folder* button on the web page: the subtitles are next to the videos, in your folder.
- Another port: in `docker-compose.yml`, change `FSTB_PORT: &port 5055` (ex. `FSTB_PORT: &port 8080`, the only place), then open
  http://localhost:8080/. With the single command: `-e FSTB_PORT=8080 -p 8080:8080` instead of `-p 5055:5055`.
- From another computer: http://&lt;the name or IP of this computer&gt;:5055/.

## Build the image yourself

From the root of the repository:

```
docker build -f docker/Dockerfile -t funscripttoolbox .
```
