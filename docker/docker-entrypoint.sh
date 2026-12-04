#!/bin/sh
# FunscriptToolbox in Docker (see README.md): the subtitles server on the folder mounted on /work.
# - First start (no configuration in /work): the configuration files and the workflow folders are created there (the 'installation'
#   verb), nothing already there is replaced.
# - Without arguments: the subtitles server (web UI on the port FSTB_PORT, 5055 in the image). With arguments: FunscriptToolbox with
#   them (ex. 'as.cfs -i ...').
set -e

# (no folder of the host mounted on /work: everything would be written in the container, and lost with it)
if ! awk '$5 == "/work" { found = 1 } END { exit !found }' /proc/self/mountinfo; then
    echo "Error: no folder mounted on /work. Start the container with your root folder on /work, ex. '-v \"C:/FSTB-CreateSubtitles2025:/work\"'" >&2
    echo "(or with Docker Compose: the line marked [TO CHANGE] in docker-compose.yml). See README.md." >&2
    exit 1
fi

# (started as root: run as the owner of the folder mounted on /work, so the files written there are his, not root's, and he can
#  still add his videos in the folders created there; the volume /fstb is writable by any user, see the Dockerfile)
if [ "$(id -u)" = "0" ]; then
    OWNER="$(stat -c %u:%g /work)"
    if [ "$OWNER" != "0:0" ]; then
        exec setpriv --reuid="${OWNER%:*}" --regid="${OWNER#*:}" --clear-groups "$0" "$@"
    fi
fi

CONFIG="--FSTB-SubtitleGenerator.config"
cd /work

if [ ! -f "$CONFIG" ]; then
    echo "First start: '$CONFIG' is not in the folder mounted on /work, creating the configuration files there..."
    TMP="$(mktemp -d)"
    (cd "$TMP" && /app/FunscriptToolbox installation)
    # (the configuration and the workflow folders; not the .sh scripts: they would start the application of the container)
    (cd "$TMP/FSTB-CreateSubtitles2025" && find . -name '*.sh' -delete && cp -r --update=none . /work/)
    rm -rf "$TMP"
fi

if [ "$#" -eq 0 ]; then
    case "$FSTB_PORT" in
        ''|*[!0-9]*)
            echo "Error: FSTB_PORT (the port of the web page) must be a number, ex. 5055 (it is '$FSTB_PORT')." >&2
            exit 1
            ;;
    esac
    set -- subtitles.create \
        --config "./$CONFIG" \
        --recursive \
        --verbose \
        --autovseq \
        --runasserver "*:$FSTB_PORT" \
        '*.mp4' '*.vseq'
fi
exec /app/FunscriptToolbox "$@"
