FROM mcr.microsoft.com/dotnet/sdk:10.0-noble

ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install --no-install-recommends -y \
    xvfb xauth xdotool x11-utils dbus-x11 pulseaudio pulseaudio-utils ffmpeg \
    libx11-6 libice6 libsm6 libfontconfig1 libfreetype6 fonts-dejavu-core fonts-noto-core fonts-noto-cjk fonts-noto-color-emoji \
    libgtk-3-0t64 libglib2.0-0t64 xdg-desktop-portal xdg-desktop-portal-gtk \
    libxrandr2 libxi6 libxcursor1 libxkbcommon0 libxcb1 libgl1 libegl1 libgl1-mesa-dri \
    libasound2t64 libsdl2-2.0-0 libgomp1 libatomic1 libsqlite3-0 file binutils ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --create-home --uid 10001 --shell /bin/bash pitcrew \
    && mkdir -p /work /cache /home/pitcrew/runtime /home/pitcrew/tmp /home/pitcrew/data /home/pitcrew/config \
    && chown -R pitcrew:pitcrew /work /cache /home/pitcrew \
    && chmod 700 /home/pitcrew/runtime

ENV HOME=/home/pitcrew XDG_RUNTIME_DIR=/home/pitcrew/runtime \
    XDG_DATA_HOME=/home/pitcrew/data XDG_CONFIG_HOME=/home/pitcrew/config TMPDIR=/home/pitcrew/tmp \
    DOTNET_CLI_HOME=/home/pitcrew DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    NUGET_PACKAGES=/cache DISPLAY=:99 SDL_AUDIODRIVER=pulseaudio LIBGL_ALWAYS_SOFTWARE=1
USER pitcrew
WORKDIR /work
CMD ["sleep", "infinity"]
