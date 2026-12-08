# Custom Lymdunistan Server Discord Bot

## Requirements
- .NET 10 SDK to build the bot, or the .NET 10 runtime to run a published build.
- libsodium for voice support (libsodium.dll in the bot's working directory on Windows).
- FFmpeg  
  This bot uses FFmpeg to convert stream to Opus in the Ogg format. You can download pre-built FFmpeg binaries [here](https://ffmpeg.org/download.html). You can either put the downloaded binary in the bot's working directory or add `ffmpeg` to PATH.

The Docker image includes the .NET 10 runtime, libsodium, and FFmpeg.

## Installation
Create a `.env` file in parent directory containing your `DISCORD_TOKEN` value.


The leaderboard monitor checks LiveBench and DeepSWE every 30 minutes and stores its deduplication state in `data/leaderboard-monitor-state.json`. The Docker Compose configuration persists this directory across container rebuilds.

The AI model catalog & release change detector watches major-lab model additions across Tiers A–D with zero API keys (first-party Hugging Face orgs, GitHub SDK enums for OpenAI/Anthropic/Gemini CLI, official provider docs & AI Studio, plus secondary corroborating catalogs OpenRouter, Models.dev, and filtered LiteLLM) and posts provider-grouped alerts to Discord channel `1495814979138617535` (overridable via `MODEL_DETECTOR_CHANNEL_ID`). Alerts require either a first-party source, an OpenRouter stealth model, or two independent secondary catalogs. Its deduplication, corroboration, and ETag state is stored in `data/model-detector-state.json`; the first poll per source establishes a silent baseline without announcing existing models.

The FrenchBreaches RSS monitor checks `https://frenchbreaches.com/feed.xml` every 15 minutes and posts one digest of new entries to Discord channel `1563595759767654542` at 21:00 Europe/Paris. Its deduplication and pending-digest state is stored in `data/french-breaches-state.json`; the first poll records the current feed without posting existing entries. Feed cache freshness can delay entries appearing in a digest.

When the r/a/dio DJ sets up or changes the thread (link or image), the bot posts it in the DJ announcements channel `1368365834166075512`, based on the `thread` event of `https://r-a-d.io/v1/sse`. The thread that is already up when the bot connects to the stream is not announced, nor is a thread being removed.

The r/a/dio news monitor checks `https://r-a-d.io/news` every 10 minutes and posts each new news in the same DJ announcements channel: its text converted to Discord markdown (schedule times shown in each reader's time zone), with its images (up to four in the embed, links for the rest). A text too long for one embed is split over several messages. Its deduplication state is stored in `data/radio-news-state.json`; the first poll records the current news without posting them, and edits to a news already posted are not announced.

From December 1 to December 25, the advent calendar posts one Christmas meme per day at 18:00 Europe/Paris in the meme channel `1368277691765227675`, with a countdown to Christmas as the message text. The meme for day N is the file `resources/advent/NN.*` (two-digit day, any extension, under Discord's 10 MB upload limit). A day whose file is missing is skipped and logged as an error; a file must be deployed before 18:00 on its day to be posted.

## Automatic deployment

GitHub Actions publishes the .NET 10 Linux release and builds its Docker image only
on pushes to `main` or `master`. The runner
streams `docker save | gzip` over SSH, the VPS imports it with `docker load`, and
Compose recreates only `lymdunette-bot`. The VPS does not compile or build images.
Runs are serialized, and superseded branch revisions are skipped.

The workflow uses these repository Actions secrets:

| Secret | Value |
| --- | --- |
| `LYMDUNETTEBOT_DEPLOY_HOST` | VPS hostname or IP address |
| `LYMDUNETTEBOT_DEPLOY_SSH_KEY` | Dedicated Ed25519 private key for this repository's CD |
| `LYMDUNETTEBOT_DEPLOY_KNOWN_HOSTS` | Verified `<deploy-host> ssh-ed25519 ...` host-key entry matching the deployment host |

The private key stays out of Git. Obtain the public host key through a trusted
administrator connection; the workflow uses strict SSH host verification.

### Server setup

The server needs Bash, Docker with Compose v2, and `flock`. Existing production
configuration stays in `/var/lymdunbot/docker-compose.yml`, with `.env` and
`./data:/app/data` preserved. Images are tagged `lymdunettebot-cd:<commit SHA>` and
selected through `/var/lymdunbot/docker-compose.cd.yml`.

Install `scripts/deploy-production.sh` as `/usr/local/sbin/lymdunettebot-cd`, owned
by root with mode `755`. Keep that installed copy synchronized when changing the
script. The dedicated public key in `/root/.ssh/authorized_keys` must use:

```text
restrict,command="/usr/local/sbin/lymdunettebot-cd" ssh-ed25519 <public-key> lymdunettebot-github-actions
```

The key permits only `check` and `deploy <commit SHA>`, with shell access and
forwarding disabled. Verify it using `ssh -i <private-key> -o IdentitiesOnly=yes
root@<deploy-host> check`. To rotate it, authorize a replacement public key,
update the private-key secret, verify access, then remove the old key entry.

### Startup and recovery

After recreation, the script waits up to 60 seconds for scheduler readiness and
requires the bot to be running with zero restarts. A failed startup fails the
workflow; recovery is manual.

To redeploy a previous image, set `image:` in
`/var/lymdunbot/docker-compose.cd.yml` to its retained tag, then run:

```sh
cd /var/lymdunbot
docker compose --project-name lymdunbot \
  -f docker-compose.yml -f docker-compose.cd.yml \
  up -d --no-deps --force-recreate --no-build lymdunette-bot
```

Check the bot's logs afterward. Keep the Compose override in manual operations,
and periodically remove old images once they are no longer needed for recovery.

