# FunscriptToolbox in Docker: the subtitles server (web UI on port 5055, or FSTB_PORT) on a folder of the host mounted on /work.
# Build, from the root of the repository: docker build -f docker/Dockerfile -t funscripttoolbox .
# How to use it: docker/README.md.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG VERSION=0.0.0
WORKDIR /src
COPY src/ src/
RUN dotnet publish src/FunscriptToolbox/FunscriptToolbox.csproj \
        -c Release -f net10.0 -r linux-x64 --self-contained false \
        -p:Version=$VERSION \
        -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
COPY --from=build /app /app
COPY docker/docker-entrypoint.sh /usr/local/bin/fstb-entrypoint.sh

# - The tools downloaded by the application (ffmpeg, Whisper) and its data: in /fstb (a volume, kept when the image is updated),
#   not next to the application (replaced with the image). The build fails if the settings are not found.
# - (the entry point: its line ends made Unix ones, whatever the checkout did)
# - /fstb and /work writable by any user (the entry point runs the application as the owner of the folder mounted on /work)
# - Fonts for the 'drawtext' of ffmpeg (the time written on the screenshots sent to the AI), for a filter that names a font of the
#   system (ex. 'C:/Windows/Fonts/Arial.ttf', a configuration older than '[FONTFILE]', the font that comes with the application): not
#   there, ffmpeg takes the 'Sans' of fontconfig instead; without any font, the screenshots failed ("Cannot find a valid font for the
#   family Sans")
RUN apt-get update \
    && apt-get install -y --no-install-recommends fontconfig fonts-dejavu-core \
    && rm -rf /var/lib/apt/lists/* \
    && sed -i 's/\r$//' /usr/local/bin/fstb-entrypoint.sh \
    && chmod +x /usr/local/bin/fstb-entrypoint.sh \
    && sed -i \
        -e 's#<value>Tools</value>#<value>/fstb/tools</value>#' \
        -e 's#<value>%appdata%\\FunscriptToolbox</value>#<value>/fstb/appdata</value>#' \
        /app/FunscriptToolbox.dll.config \
    && grep -q '<value>/fstb/tools</value>' /app/FunscriptToolbox.dll.config \
    && grep -q '<value>/fstb/appdata</value>' /app/FunscriptToolbox.dll.config \
    && mkdir -p /fstb/tools /fstb/appdata /fstb/home /work \
    && chmod -R a+rwX /fstb /work

# (NVIDIA: used when the container is started with the card, ex. '--gpus all', with the NVIDIA Container Toolkit on the host;
#  'video': the decoding of the videos by ffmpeg)
# (FSTB_PORT: the port of the web page, ex. '-e FSTB_PORT=8080 -p 8080:8080'; FSTB_EXTRA_ARGS: more options for the application,
#  ex. '-e FSTB_EXTRA_ARGS=--appupdate'; see docker-entrypoint.sh)
ENV HOME=/fstb/home \
    FSTB_PORT=5055 \
    FSTB_EXTRA_ARGS="" \
    NVIDIA_VISIBLE_DEVICES=all \
    NVIDIA_DRIVER_CAPABILITIES=compute,video,utility

VOLUME ["/fstb"]
WORKDIR /work
EXPOSE 5055
ENTRYPOINT ["/usr/local/bin/fstb-entrypoint.sh"]
