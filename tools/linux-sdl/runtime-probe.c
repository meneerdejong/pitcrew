/* Real PulseAudio PCM and reopen check for the private SDL2 build on the minimum libc baseline. */
#include <SDL.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int capture_tone(const SDL_AudioSpec *wanted, const char *stage)
{
    SDL_AudioSpec actual;
    uint32_t started = SDL_GetTicks();
    SDL_AudioDeviceID input = SDL_OpenAudioDevice(NULL, 1, wanted, &actual, 0);
    if (!input) { fprintf(stderr, "%s open failed: %s\n", stage, SDL_GetError()); return 0; }
    SDL_PauseAudioDevice(input, 0);
    int16_t samples[1920];
    size_t bytes = 0;
    double peak = 0;
    while (SDL_GetTicks() - started < 3000 && (bytes < 19200 || peak < .15)) {
        uint32_t read = SDL_DequeueAudio(input, samples, sizeof(samples));
        bytes += read;
        for (uint32_t i = 0; i < read / sizeof(int16_t); i++) {
            double value = fabs(samples[i] / 32768.0);
            if (value > peak) peak = value;
        }
        SDL_Delay(5);
    }
    printf("%s: %zu real PCM bytes, peak %.4f, latency %ums\n", stage, bytes, peak, SDL_GetTicks() - started);
    SDL_CloseAudioDevice(input);
    return bytes >= 19200 && peak > .15;
}

int main(void)
{
    SDL_version version;
    SDL_GetVersion(&version);
    printf("SDL2 runtime %u.%u.%u\n", version.major, version.minor, version.patch);
    if (version.major != 2 || version.minor != 32 || version.patch != 10) return 1;
    if (SDL_InitSubSystem(SDL_INIT_AUDIO) != 0) { fprintf(stderr, "SDL audio init: %s\n", SDL_GetError()); return 1; }
    const char *driver = SDL_GetCurrentAudioDriver();
    printf("Audio backend %s\n", driver ? driver : "missing");
    if (!driver || strcmp(driver, "pulseaudio") != 0) { SDL_Quit(); return 1; }
    SDL_AudioSpec wanted;
    SDL_zero(wanted);
    wanted.freq = 48000; wanted.format = AUDIO_S16SYS; wanted.channels = 1; wanted.samples = 1024;
    SDL_AudioSpec actual;
    SDL_AudioDeviceID output = SDL_OpenAudioDevice(NULL, 0, &wanted, &actual, 0);
    if (!output) { fprintf(stderr, "Output open: %s\n", SDL_GetError()); SDL_Quit(); return 1; }
    const size_t frames = 48000 * 60;
    int16_t *tone = malloc(frames * sizeof(int16_t));
    if (!tone) { SDL_CloseAudioDevice(output); SDL_Quit(); return 1; }
    for (size_t i = 0; i < frames; i++) tone[i] = (int16_t)(sin(2.0 * 3.14159265358979323846 * 440.0 * (double)i / 48000.0) * 10000.0);
    if (SDL_QueueAudio(output, tone, (uint32_t)(frames * sizeof(int16_t))) != 0) {
        fprintf(stderr, "Queue actual PCM: %s\n", SDL_GetError()); free(tone); SDL_CloseAudioDevice(output); SDL_Quit(); return 1;
    }
    free(tone);
    SDL_PauseAudioDevice(output, 0);
    SDL_Delay(100); /* Both opens below start while the source is already continuously producing. */
    int initial = capture_tone(&wanted, "Initial live-source capture");
    int reopened = capture_tone(&wanted, "Reopened live-source capture");
    FILE *maps = fopen("/proc/self/maps", "r");
    if (maps) {
        char line[4096];
        while (fgets(line, sizeof(line), maps)) if (strstr(line, "libSDL2-2.0.so.0")) fputs(line, stdout);
        fclose(maps);
    }
    SDL_PauseAudioDevice(output, 1); SDL_ClearQueuedAudio(output); SDL_CloseAudioDevice(output); SDL_Quit();
    puts(initial && reopened ? "PASS private SDL2 load and both real PCM captures" : "FAIL private SDL2 capture");
    return initial && reopened ? 0 : 1;
}
