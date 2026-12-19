/* SPDX-License-Identifier: GPL-3.0-only */
/* Prototype for the Lite local FMOD audio worker. No SDK source or game assets are embedded. */
#include <windows.h>
#include <errno.h>
#include <float.h>
#include <math.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define FMOD_VERSION 0x00020105u
#define FMOD_STUDIO_INIT_SYNCHRONOUS_UPDATE 0x00000004u
#define FMOD_OUTPUTTYPE_NOSOUND 2
#define FMOD_OUTPUTTYPE_NOSOUND_NRT 4
#define FMOD_OUTPUTTYPE_WASAPI 6
#define FMOD_CHANNELCONTROL_DSP_HEAD -1
#define FMOD_ERR_EVENT_NOTFOUND 74
#define FMOD_STUDIO_PLAYBACK_PLAYING 0
#define FMOD_STUDIO_PLAYBACK_SUSTAINING 1
#define FMOD_STUDIO_PLAYBACK_STOPPED 2
#define FMOD_STUDIO_STOP_ALLOWFADEOUT 0
#define FMOD_STUDIO_STOP_IMMEDIATE 1
#define FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_MARKER 0x00000800u
#define FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_BEAT 0x00001000u
#define MUSIC_TIMELINE_CALLBACKS (FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_MARKER | FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_BEAT)
#define FMOD_STUDIO_USER_PROPERTY_TYPE_FLOAT 2
#define FMOD_STUDIO_PARAMETER_GAME_CONTROLLED 0
#define FMOD_STUDIO_PARAMETER_READONLY 0x00000001u
#define FMOD_STUDIO_PARAMETER_AUTOMATIC 0x00000002u
#define FMOD_STUDIO_PARAMETER_GLOBAL 0x00000004u
#define MAX_TRACKED_VOICES 128
#define MAX_PATH_CHARS 2048
#define MAX_LINE 1024
#define AMBIENCE_LAYERS 12
#define AMBIENCE_PARAMETERS 16
#define MAX_EVENT_PATH 385
#define MAX_COORDINATE 1000000.0f

typedef void *handle;
typedef int (WINAPI *event_callback)(unsigned, handle, void *);
typedef struct { const char *name; int position; } timeline_marker;
typedef struct { int bar, beat, position; float tempo; int signature_upper, signature_lower; } timeline_beat;
typedef struct { handle instance; unsigned type; int position; } music_timeline_event;
typedef struct { float x, y, z; } vector3;
typedef struct { vector3 position, velocity, forward, up; } attributes3d;
typedef struct { int numsamples; float peak[32], rms[32]; short channels; } metering_info;
typedef struct { unsigned data1; unsigned short data2, data3; unsigned char data4[8]; } fmod_guid;
typedef struct { unsigned data1, data2; } parameter_id;
typedef struct {
    const char *name;
    int type;
    union { int integer; float floating; const char *string; } value;
} event_user_property;
typedef struct {
    const char *name;
    parameter_id id;
    float minimum, maximum, default_value;
    int type;
    unsigned flags;
} parameter_description;
typedef struct {
    uint32_t id;
    handle instance;
    handle stealing_event;
    uint32_t start_frame;
    float volume;
    int three_d;
    float previous_x, previous_y;
    parameter_id intensity, intensity2, speed, lowpass, energy;
    parameter_id ambience[AMBIENCE_PARAMETERS];
    int is_ambience, is_underwater;
    float underwater_intensity;
    int owns_music;
    int music_preroll;
    int music_bars_observed;
} tracked_voice;

typedef struct {
    handle instance;
    parameter_id intensity;
    float intensity_value, gain;
} music_reverb_state;

#define FMOD_FUNCTIONS(CORE, STUDIO) \
    CORE(FMOD_System_GetVersion, handle, unsigned *) \
    CORE(FMOD_System_GetOutput, handle, int *) \
    CORE(FMOD_System_SetOutput, handle, int) \
    CORE(FMOD_System_GetNumDrivers, handle, int *) \
    CORE(FMOD_System_GetDriverInfo, handle, int, char *, int, fmod_guid *, int *, int *, int *) \
    CORE(FMOD_System_GetDriver, handle, int *) \
    CORE(FMOD_System_SetDriver, handle, int) \
    CORE(FMOD_System_SetDSPBufferSize, handle, unsigned, int) \
    CORE(FMOD_System_Set3DSettings, handle, float, float, float) \
    CORE(FMOD_System_GetMasterChannelGroup, handle, handle *) \
    CORE(FMOD_ChannelGroup_GetDSP, handle, int, handle *) \
    CORE(FMOD_DSP_SetMeteringEnabled, handle, int, int) \
    CORE(FMOD_DSP_GetMeteringInfo, handle, metering_info *, metering_info *) \
    STUDIO(FMOD_Studio_System_Create, handle *, unsigned) \
    STUDIO(FMOD_Studio_System_GetCoreSystem, handle, handle *) \
    STUDIO(FMOD_Studio_System_Initialize, handle, int, unsigned, unsigned, void *) \
    STUDIO(FMOD_Studio_System_Update, handle) \
    STUDIO(FMOD_Studio_System_LoadBankFile, handle, const char *, unsigned, handle *) \
    STUDIO(FMOD_Studio_System_GetBus, handle, const char *, handle *) \
    STUDIO(FMOD_Studio_System_GetEvent, handle, const char *, handle *) \
    STUDIO(FMOD_Studio_Bank_GetEventCount, handle, int *) \
    STUDIO(FMOD_Studio_Bank_GetEventList, handle, handle *, int, int *) \
    STUDIO(FMOD_Studio_System_SetListenerAttributes, handle, int, const attributes3d *, const vector3 *) \
    STUDIO(FMOD_Studio_System_Release, handle) \
    STUDIO(FMOD_Studio_Bus_SetVolume, handle, float) \
    STUDIO(FMOD_Studio_Bus_GetVolume, handle, float *, float *) \
    STUDIO(FMOD_Studio_Bus_SetPaused, handle, int) \
    STUDIO(FMOD_Studio_EventDescription_Is3D, handle, int *) \
    STUDIO(FMOD_Studio_EventDescription_IsOneshot, handle, int *) \
    STUDIO(FMOD_Studio_EventDescription_GetLength, handle, int *) \
    STUDIO(FMOD_Studio_EventDescription_GetMinimumDistance, handle, float *) \
    STUDIO(FMOD_Studio_EventDescription_GetMaximumDistance, handle, float *) \
    STUDIO(FMOD_Studio_EventDescription_GetPath, handle, char *, int, int *) \
    STUDIO(FMOD_Studio_EventDescription_GetParameterDescriptionByName, handle, const char *, parameter_description *) \
    STUDIO(FMOD_Studio_EventDescription_GetUserProperty, handle, const char *, event_user_property *) \
    STUDIO(FMOD_Studio_EventDescription_CreateInstance, handle, handle *) \
    STUDIO(FMOD_Studio_EventInstance_Set3DAttributes, handle, const attributes3d *) \
    STUDIO(FMOD_Studio_EventInstance_Get3DAttributes, handle, attributes3d *) \
    STUDIO(FMOD_Studio_EventInstance_SetVolume, handle, float) \
    STUDIO(FMOD_Studio_EventInstance_SetPaused, handle, int) \
    STUDIO(FMOD_Studio_EventInstance_SetParameterByID, handle, parameter_id, float, int) \
    STUDIO(FMOD_Studio_EventInstance_GetParameterByID, handle, parameter_id, float *, float *) \
    STUDIO(FMOD_Studio_EventInstance_SetCallback, handle, event_callback, unsigned) \
    STUDIO(FMOD_Studio_EventInstance_Start, handle) \
    STUDIO(FMOD_Studio_EventInstance_GetPlaybackState, handle, int *) \
    STUDIO(FMOD_Studio_EventInstance_GetTimelinePosition, handle, int *) \
    STUDIO(FMOD_Studio_EventInstance_Stop, handle, int) \
    STUDIO(FMOD_Studio_EventInstance_Release, handle)

#define DECLARE(name, ...) static int (WINAPI *name)(__VA_ARGS__);
FMOD_FUNCTIONS(DECLARE, DECLARE)
#undef DECLARE

static handle studio_system, root_bus, meter_dsp, music_reverb_bus;
static music_reverb_state music_reverb;
static int main_mix_audible = 1;
enum { EFFECTS_REVERB, EFFECTS_UI, EFFECTS_GAME, EFFECTS_LOWPASS, AMBIENT, MUSIC, MUSIC_INTRO, MIX_BUS_COUNT };
static const char *const mix_bus_names[MIX_BUS_COUNT] = {
    "bus:/ambience+reverb", "bus:/Ui", "bus:/game_sfx", "bus:/lowpass",
    "bus:/ambient", "bus:/music", "bus:/music_intro_etc",
};
static handle mix_buses[MIX_BUS_COUNT];
static const char *const ambience_parameter_names[AMBIENCE_PARAMETERS] = {
    "vault", "wandcave", "cave", "crypt", "temple", "desert", "hills", "snowcastle",
    "snowcave", "rainforest", "excavationsite", "fungicave",
    "altitude_normalized", "rain", "rain_pan", "sky_light",
};
static HMODULE core_dll, studio_dll;
static wchar_t install_root[MAX_PATH_CHARS];
static const char *const stock_banks[] = {
    "Master Bank.strings.bank", "Master Bank.bank", "ambience.bank",
    "animals.bank", "event_cues.bank", "explosion.bank", "fx.bank", "items.bank",
    "materials.bank", "misc.bank", "player.bank", "projectiles.bank", "ui.bank",
    "music.bank", "music01.bank", "music02.bank", "music03.bank", "music04.bank", "music05.bank",
    "music06.bank", "music07.bank", "music08.bank", "music09.bank", "music10.bank", "music11.bank"
};
static handle loaded_banks[ARRAYSIZE(stock_banks)];
static struct {
    handle system, root, bus, meter;
    handle banks[ARRAYSIZE(stock_banks)];
    handle underwater;
    parameter_id underwater_intensity;
    uint32_t underwater_source;
} ambience;
static attributes3d listener;
static int listener_registered;
static float ambience_gain = 1.f, output_volume = 1.f;
static int paused, measure_output;
static int requested_nosound, auto_nosound_fallback;
static int requested_driver = -1;
static ULONGLONG last_output_probe_ms;
static tracked_voice voices[MAX_TRACKED_VOICES];
static SRWLOCK music_timeline_lock = SRWLOCK_INIT;
static music_timeline_event music_timeline[MAX_TRACKED_VOICES];
static size_t music_timeline_count;
static int music_timeline_overflow;
static unsigned meter_blocks, meter_audible;
static float meter_peak;
static int active = 1;

static void write_reply(const char *format, ...) {
    va_list args;
    va_start(args, format);
    if (vfprintf(stdout, format, args) < 0) active = 0;
    va_end(args);
    if (fflush(stdout)) active = 0;
}

static void error(uint32_t request, const char *stage, int code) {
    write_reply("ERROR\t%lu\t%s\t%d\n", (unsigned long)request, stage, code);
}

static attributes3d position(float x, float y, float z) {
    const attributes3d at = { {x, y, z}, {0, 0, 0}, {0, 0, 1}, {0, 1, 0} };
    return at;
}

static int absolute_path(const wchar_t *path) {
    size_t size = wcslen(path);
    if (size < 3) return 0;
    return (path[1] == L':' && (path[2] == L'\\' || path[2] == L'/')) ||
           (path[0] == L'\\' && path[1] == L'\\');
}

static HMODULE load_dll(const wchar_t *name, const char *stage) {
    wchar_t path[MAX_PATH_CHARS];
    if (swprintf(path, MAX_PATH_CHARS, L"%ls\\%ls", install_root, name) < 0) {
        error(0, stage, -1);
        return NULL;
    }
    HMODULE result = LoadLibraryExW(path, NULL,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!result) error(0, stage, (int)GetLastError());
    return result;
}

static int load_api(void) {
    core_dll = load_dll(L"fmod.dll", "dll-core");
    if (!core_dll) return 0;
    studio_dll = load_dll(L"fmodstudio.dll", "dll-studio");
    if (!studio_dll) return 0;
#define RESOLVE(library, name) \
    name = (void *)GetProcAddress(library, #name); \
    if (!name) { error(0, "missing-export", (int)GetLastError()); return 0; }
#define LOAD_CORE(name, ...) RESOLVE(core_dll, name)
#define LOAD_STUDIO(name, ...) RESOLVE(studio_dll, name)
    FMOD_FUNCTIONS(LOAD_CORE, LOAD_STUDIO)
#undef LOAD_STUDIO
#undef LOAD_CORE
#undef RESOLVE
    return 1;
}

static int stock_bank_index(const char *name) {
    for (unsigned i = 0; i < ARRAYSIZE(stock_banks); ++i)
        if (!_stricmp(name, stock_banks[i])) return (int)i;
    return -1;
}

static int valid_event(const char *path) {
    if (strncmp(path, "event:/", 7) || !path[7] || strlen(path) >= MAX_EVENT_PATH ||
        !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, NULL, 0)) return 0;
    const char *segment = path + 7;
    for (const char *c = segment; ; ++c) {
        unsigned char value = (unsigned char)*c;
        if (value == 0 || value == '/') {
            size_t length = (size_t)(c - segment);
            if (!length || (length == 1 && segment[0] == '.') ||
                (length == 2 && segment[0] == '.' && segment[1] == '.')) return 0;
            if (!value) return 1;
            segment = c + 1;
        } else if (value < 32 || value == 127 || value == '\\' || value == ':') {
            return 0;
        }
    }
}

static int load_bank_into(handle system, handle *banks, int bank_index) {
    if (banks[bank_index]) return 0;

    wchar_t bank_name[64], path[MAX_PATH_CHARS];
    char path_utf8[MAX_PATH_CHARS * 4];
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, stock_banks[bank_index], -1, bank_name, ARRAYSIZE(bank_name)) ||
        swprintf(path, MAX_PATH_CHARS, L"%ls\\data\\audio\\Desktop\\%ls", install_root, bank_name) < 0 ||
        !WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, path, -1, path_utf8, sizeof(path_utf8), NULL, NULL))
        return -1;

    handle bank = NULL;
    int result = FMOD_Studio_System_LoadBankFile(system, path_utf8, 0, &bank);
    if (!result) banks[bank_index] = bank;
    return result;
}

static int load_bank(int bank_index) {
    return load_bank_into(studio_system, loaded_banks, bank_index);
}

static void check_music(uint32_t request, const char *path) {
    handle description;
    int result = FMOD_Studio_System_GetEvent(studio_system, path, &description);
    for (int i = stock_bank_index("music.bank"); result && i < (int)ARRAYSIZE(stock_banks); ++i) {
        if (load_bank(i) == 0)
            result = FMOD_Studio_System_GetEvent(studio_system, path, &description);
    }
    if (result) { error(request, "music-event", result); return; }
    event_user_property property;
    result = FMOD_Studio_EventDescription_GetUserProperty(description, "group", &property);
    if (result || property.type != FMOD_STUDIO_USER_PROPERTY_TYPE_FLOAT || !isfinite(property.value.floating)) {
        error(request, "music-group", result ? result : -1);
        return;
    }
    write_reply("MUSIC_GROUP\t%lu\t%.9g\n", (unsigned long)request, property.value.floating);
}

static int valid_music_region(const char *region) {
    size_t length = strlen(region);
    if (!length || length > 64) return 0;
    for (size_t i = 0; i < length; ++i) {
        const char c = region[i];
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return 0;
    }
    return 1;
}

static void pick_music(uint32_t request, const char *region, const char *previous) {
    char prefix[96], chosen[MAX_EVENT_PATH] = {0};
    size_t prefix_length = (size_t)snprintf(prefix, sizeof(prefix), "event:/music/%s/", region);
    unsigned choices = 0;
    int found_previous = 0;
    for (int i = stock_bank_index("music.bank"); i < (int)ARRAYSIZE(stock_banks); ++i) {
        if (load_bank(i) != 0) continue;
        handle descriptions[128];
        int count = 0;
        int result = FMOD_Studio_Bank_GetEventCount(loaded_banks[i], &count);
        if (result || count < 0 || count > (int)ARRAYSIZE(descriptions)) {
            error(request, "music-bank-inventory", result ? result : -1);
            return;
        }
        if (!count) continue;
        result = FMOD_Studio_Bank_GetEventList(loaded_banks[i], descriptions, count, &count);
        if (result) { error(request, "music-bank-inventory", result); return; }
        for (int j = 0; j < count; ++j) {
            char path[MAX_EVENT_PATH];
            if (FMOD_Studio_EventDescription_GetPath(descriptions[j], path, sizeof(path), NULL) != 0 ||
                strncmp(path, prefix, prefix_length) != 0) continue;
            const char *suffix = path + prefix_length;
            if (strlen(suffix) != 2 || suffix[0] < '0' || suffix[0] > '9' || suffix[1] < '0' || suffix[1] > '9')
                continue;
            if (!strcmp(path, previous)) found_previous = 1;
            else if ((unsigned)rand() % ++choices == 0) strcpy(chosen, path);
        }
    }
    if (choices || found_previous)
        write_reply("MUSIC_PICKED\t%lu\t%s\n", (unsigned long)request, choices ? chosen : previous);
    else
        write_reply("SKIP\t%lu\n", (unsigned long)request);
}

static tracked_voice *find_voice(uint32_t id) {
    for (unsigned i = 0; i < ARRAYSIZE(voices); ++i)
        if (id ? voices[i].id == id : !voices[i].instance) return &voices[i];
    return NULL;
}

static int music_has_property(handle event, const char *name) {
    // Noita's playback checks the lookup result, including a property whose authored value is zero.
    event_user_property property;
    return !FMOD_Studio_EventDescription_GetUserProperty(event, name, &property);
}

static void music_float_property(handle event, const char *name, char *value, size_t size) {
    event_user_property property;
    if (!FMOD_Studio_EventDescription_GetUserProperty(event, name, &property) &&
        property.type == FMOD_STUDIO_USER_PROPERTY_TYPE_FLOAT && isfinite(property.value.floating))
        snprintf(value, size, "%.9g", property.value.floating);
}

static void write_music_metadata(handle event, uint32_t voice_id) {
    char fade_speed[32] = "-";
    char energy_down[32] = "-";
    music_float_property(event, "fade_out_speed_multiplier", fade_speed, sizeof(fade_speed));
    music_float_property(event, "fade_down_speed_multiplier", energy_down, sizeof(energy_down));
    write_reply("MUSIC_META\t%lu\t%d\t%d\t%d\t%d\t%s\t%s\n", (unsigned long)voice_id,
        music_has_property(event, "end_fast"),
        music_has_property(event, "no_fade_on_same_biome"),
        music_has_property(event, "force_fade_on_different_biome"),
        music_has_property(event, "fade_on_different_biome"), fade_speed, energy_down);
}

static int WINAPI on_music_timeline(unsigned type, handle instance, void *parameters) {
    if (!parameters) return 0;
    int position;
    if (type == FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_MARKER) {
        const timeline_marker *marker = parameters;
        if (!marker->name || strcmp(marker->name, "end_fast")) return 0;
        position = marker->position;
    } else if (type == FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_BEAT) {
        const timeline_beat *beat = parameters;
        if (beat->beat != 1) return 0;
        position = beat->position;
    } else return 0;

    // The worker owns all replies. A callback only copies the scalar data,
    // which FMOD invalidates when the callback returns.
    AcquireSRWLockExclusive(&music_timeline_lock);
    if (music_timeline_count == ARRAYSIZE(music_timeline))
        music_timeline_overflow = 1;
    else
        music_timeline[music_timeline_count++] = (music_timeline_event){instance, type, position};
    ReleaseSRWLockExclusive(&music_timeline_lock);
    return 0;
}

static void detach_music_callback(const tracked_voice *voice) {
    if (!voice->owns_music) return;
    FMOD_Studio_EventInstance_SetCallback(voice->instance, NULL, MUSIC_TIMELINE_CALLBACKS);
    AcquireSRWLockExclusive(&music_timeline_lock);
    size_t retained = 0;
    for (size_t i = 0; i < music_timeline_count; ++i)
        if (music_timeline[i].instance != voice->instance)
            music_timeline[retained++] = music_timeline[i];
    music_timeline_count = retained;
    ReleaseSRWLockExclusive(&music_timeline_lock);
}

static int poll_music_timeline(void) {
    music_timeline_event pending[ARRAYSIZE(music_timeline)];
    AcquireSRWLockExclusive(&music_timeline_lock);
    const size_t count = music_timeline_count;
    const int overflow = music_timeline_overflow;
    memcpy(pending, music_timeline, count * sizeof(*pending));
    music_timeline_count = 0;
    music_timeline_overflow = 0;
    ReleaseSRWLockExclusive(&music_timeline_lock);
    if (overflow) { error(0, "music-timeline-overflow", -1); return 0; }

    for (size_t i = 0; i < count && active; ++i) {
        for (size_t j = 0; j < ARRAYSIZE(voices); ++j) {
            tracked_voice *voice = &voices[j];
            if (!voice->owns_music || voice->instance != pending[i].instance) continue;
            if (pending[i].type == FMOD_STUDIO_EVENT_CALLBACK_TIMELINE_MARKER)
                write_reply("MUSIC_END_FAST\t%lu\t%d\n", (unsigned long)voice->id, pending[i].position);
            // The original counts first beats, even if a track starts in a later authored bar.
            else if (voice->music_bars_observed < 2 && ++voice->music_bars_observed == 2)
                write_reply("MUSIC_BARS_READY\t%lu\n", (unsigned long)voice->id);
            break;
        }
    }
    return 1;
}

static int find_local_parameter(handle event, const char *name, parameter_id *id) {
    parameter_description parameter;
    int result = FMOD_Studio_EventDescription_GetParameterDescriptionByName(event, name, &parameter);
    if (result == FMOD_ERR_EVENT_NOTFOUND) return 0;
    if (result) return result;
    // An emitter may change its own parameters without changing any other voice or the mix.
    const unsigned unsupported = FMOD_STUDIO_PARAMETER_READONLY | FMOD_STUDIO_PARAMETER_AUTOMATIC |
                                 FMOD_STUDIO_PARAMETER_GLOBAL;
    if (parameter.type == FMOD_STUDIO_PARAMETER_GAME_CONTROLLED && !(parameter.flags & unsupported))
        *id = parameter.id;
    return 0;
}

static int release_instance(handle instance) {
    int result = FMOD_Studio_EventInstance_Release(instance);
    if (result) {
        FMOD_Studio_EventInstance_Stop(instance, FMOD_STUDIO_STOP_IMMEDIATE);
        FMOD_Studio_EventInstance_Release(instance);
        fprintf(stderr, "event instance release returned %d\n", result);
    }
    return result;
}

static int update_parameter(handle instance, parameter_id id, float value) {
    if (!id.data1 && !id.data2) return 0;
    return FMOD_Studio_EventInstance_SetParameterByID(instance, id, value, 0);
}

static void stop_ambience_underwater(int mode) {
    if (ambience.underwater) {
        if (FMOD_Studio_EventInstance_Stop(ambience.underwater, mode) && mode != FMOD_STUDIO_STOP_IMMEDIATE)
            FMOD_Studio_EventInstance_Stop(ambience.underwater, FMOD_STUDIO_STOP_IMMEDIATE);
        release_instance(ambience.underwater);
    }
    ambience.underwater = NULL;
    ambience.underwater_source = 0;
}

static int sync_ambience_underwater(void) {
    if (!ambience.system) return 0;
    const tracked_voice *source = NULL;
    for (size_t i = 0; i < ARRAYSIZE(voices); ++i) {
        if (voices[i].id && voices[i].is_underwater) { source = &voices[i]; break; }
    }
    if (!source || ambience.underwater_source != source->id)
        stop_ambience_underwater(FMOD_STUDIO_STOP_ALLOWFADEOUT);
    if (!source) return 0;
    if (ambience.underwater)
        return update_parameter(ambience.underwater, ambience.underwater_intensity, source->underwater_intensity);

    // The original Master Bank contains this control event. Its snapshot acts on
    // this system's environment buses even though the event's own volume is zero.
    handle description;
    int result = FMOD_Studio_System_GetEvent(ambience.system, "event:/fx/fx_underwater", &description);
    if (!result) result = find_local_parameter(description, "intensity", &ambience.underwater_intensity);
    if (!result && !ambience.underwater_intensity.data1 && !ambience.underwater_intensity.data2)
        result = FMOD_ERR_EVENT_NOTFOUND;
    if (!result) result = FMOD_Studio_EventDescription_CreateInstance(description, &ambience.underwater);
    if (!result) result = FMOD_Studio_EventInstance_SetVolume(ambience.underwater, 0.f);
    if (!result) result = update_parameter(ambience.underwater, ambience.underwater_intensity, source->underwater_intensity);
    if (!result) result = FMOD_Studio_EventInstance_Start(ambience.underwater);
    if (result) stop_ambience_underwater(FMOD_STUDIO_STOP_IMMEDIATE);
    else ambience.underwater_source = source->id;
    return result;
}

static int close_ambience(void) {
    stop_ambience_underwater(FMOD_STUDIO_STOP_IMMEDIATE);
    int result = ambience.system ? FMOD_Studio_System_Release(ambience.system) : 0;
    memset(&ambience, 0, sizeof(ambience));
    return result;
}

static void ambience_error(const char *stage, int result) {
    if (!result) return;
    fprintf(stderr, "ambience %s returned %d\n", stage, result);
    int released = close_ambience();
    if (released) fprintf(stderr, "ambience system release returned %d\n", released);
    for (size_t i = 0; i < ARRAYSIZE(voices); ++i) {
        if (!voices[i].id || !voices[i].is_ambience) continue;
        write_reply("VOICE_END\t%lu\n", (unsigned long)voices[i].id);
        voices[i] = (tracked_voice){0};
    }
}

static int setup_meter(handle core, handle *meter) {
    handle group;
    int result = FMOD_System_GetMasterChannelGroup(core, &group);
    if (!result) result = FMOD_ChannelGroup_GetDSP(group, FMOD_CHANNELCONTROL_DSP_HEAD, meter);
    if (!result) result = FMOD_DSP_SetMeteringEnabled(*meter, 0, 1);
    return result;
}

static int create_studio_system(handle *system_out, handle *core_out, int max_channels, int *used_fallback) {
    handle system = NULL, core = NULL;
    int result = FMOD_Studio_System_Create(&system, FMOD_VERSION);
    if (!result) result = FMOD_Studio_System_GetCoreSystem(system, &core);
    if (!result) {
        if (measure_output) {
            result = FMOD_System_SetOutput(core, FMOD_OUTPUTTYPE_NOSOUND_NRT);
        } else {
            // The installed Noita uses this buffer for its normal real-time output.
            int buffer_result = FMOD_System_SetDSPBufferSize(core, 256, 4);
            if (buffer_result) fprintf(stderr, "FMOD DSP buffer 256x4 returned %d\n", buffer_result);
            if (requested_nosound || auto_nosound_fallback) {
                result = FMOD_System_SetOutput(core, FMOD_OUTPUTTYPE_NOSOUND);
            } else if (requested_driver >= 0) {
                int driver_count = 0;
                if (FMOD_System_GetNumDrivers(core, &driver_count) || requested_driver >= driver_count ||
                    FMOD_System_SetDriver(core, requested_driver)) {
                    requested_driver = -1;
                    if (driver_count > 0) (void)FMOD_System_SetDriver(core, 0);
                }
            }
        }
    }
    if (!result)
        result = FMOD_Studio_System_Initialize(system, max_channels, FMOD_STUDIO_INIT_SYNCHRONOUS_UPDATE, 0, NULL);
    if (result && !measure_output && !requested_nosound && !auto_nosound_fallback) {
        fprintf(stderr, "FMOD Studio initialize returned %d; degrading to NOSOUND\n", result);
        if (system) FMOD_Studio_System_Release(system);
        system = core = NULL;
        result = FMOD_Studio_System_Create(&system, FMOD_VERSION);
        if (!result) result = FMOD_Studio_System_GetCoreSystem(system, &core);
        if (!result) (void)FMOD_System_SetDSPBufferSize(core, 256, 4);
        if (!result) result = FMOD_System_SetOutput(core, FMOD_OUTPUTTYPE_NOSOUND);
        if (!result)
            result = FMOD_Studio_System_Initialize(system, max_channels, FMOD_STUDIO_INIT_SYNCHRONOUS_UPDATE, 0, NULL);
    }
    if (result) {
        if (system) FMOD_Studio_System_Release(system);
        *system_out = NULL;
        *core_out = NULL;
        return result;
    }
    if (!measure_output && !requested_nosound && used_fallback) {
        int actual_out = 0;
        if (!FMOD_System_GetOutput(core, &actual_out) && actual_out != FMOD_OUTPUTTYPE_WASAPI) {
            *used_fallback = 1;
            last_output_probe_ms = GetTickCount64();
        }
    }
    *system_out = system;
    *core_out = core;
    return 0;
}

static int apply_core_driver(handle studio, int nosound, int driver_index, int *degraded_out) {
    handle core = NULL;
    int result = FMOD_Studio_System_GetCoreSystem(studio, &core);
    if (result) return result;
    int out_type = 0;
    result = FMOD_System_GetOutput(core, &out_type);
    if (result) return result;
    if (nosound) {
        if (out_type != FMOD_OUTPUTTYPE_NOSOUND)
            result = FMOD_System_SetOutput(core, FMOD_OUTPUTTYPE_NOSOUND);
        if (!result && degraded_out) *degraded_out = 0;
        return result;
    }
    if (out_type != FMOD_OUTPUTTYPE_WASAPI) {
        result = FMOD_System_SetOutput(core, FMOD_OUTPUTTYPE_WASAPI);
        if (result) return result;
        result = FMOD_System_GetOutput(core, &out_type);
        if (result) return result;
    }
    if (out_type != FMOD_OUTPUTTYPE_WASAPI) {
        if (driver_index >= 0) return -1;
        if (degraded_out) {
            *degraded_out = 1;
            last_output_probe_ms = GetTickCount64();
        }
        return 0;
    }
    if (degraded_out) *degraded_out = 0;
    int count = 0;
    result = FMOD_System_GetNumDrivers(core, &count);
    if (result) return result;
    if (driver_index >= 0) {
        if (driver_index >= count) return -1;
        return FMOD_System_SetDriver(core, driver_index);
    }
    return count > 0 ? FMOD_System_SetDriver(core, 0) : 0;
}

static void query_devices(uint32_t request) {
    handle core = NULL;
    int out_type = 0, num_drivers = 0, cur_driver = -1, rate = 0, mode = 0, channels = 0;
    int result = FMOD_Studio_System_GetCoreSystem(studio_system, &core);
    if (!result) result = FMOD_System_GetOutput(core, &out_type);
    if (!result) result = FMOD_System_GetNumDrivers(core, &num_drivers);
    if (!result && num_drivers > 0) result = FMOD_System_GetDriver(core, &cur_driver);
    if (result) { error(request, "devices", result); return; }
    char name[256] = "-";
    if (num_drivers > 0) {
        int query_index = (cur_driver >= 0 && cur_driver < num_drivers) ? cur_driver : 0;
        char raw_name[256] = {0};
        fmod_guid guid = {0};
        if (!FMOD_System_GetDriverInfo(core, query_index, raw_name, sizeof(raw_name), &guid, &rate, &mode, &channels) &&
            raw_name[0]) {
            size_t out = 0;
            for (size_t i = 0; raw_name[i] && out + 1 < sizeof(name); ++i) {
                unsigned char c = (unsigned char)raw_name[i];
                name[out++] = (c < 32 || c == 127 || c == '\t') ? ' ' : (char)c;
            }
            name[out] = 0;
            if (!out) strcpy(name, "-");
        }
    }
    write_reply("DEVICES\t%lu\t%d\t%d\t%d\t%d\t%d\t%s\n",
                (unsigned long)request, out_type, cur_driver, num_drivers, rate, channels, name);
}

static void probe_output_recovery(void) {
    if (measure_output || requested_nosound || !auto_nosound_fallback) return;
    ULONGLONG now = GetTickCount64();
    if (now - last_output_probe_ms < 1000) return;
    last_output_probe_ms = now;
    int main_degraded = 1;
    int main_err = apply_core_driver(studio_system, 0, requested_driver, &main_degraded);
    if (main_err && requested_driver >= 0) {
        requested_driver = -1;
        main_err = apply_core_driver(studio_system, 0, -1, &main_degraded);
    }
    if (main_err || main_degraded) return;
    int amb_degraded = 0;
    if (ambience.system) {
        int amb_err = apply_core_driver(ambience.system, 0, requested_driver, &amb_degraded);
        if (amb_err && requested_driver >= 0) {
            requested_driver = -1;
            amb_err = apply_core_driver(ambience.system, 0, -1, &amb_degraded);
        }
        ambience_error("driver-recover", amb_err);
        if (amb_err || amb_degraded) return;
    }
    auto_nosound_fallback = 0;
}

static int open_ambience(void) {
    if (ambience.system) return 0;
    handle core = NULL;
    int amb_fallback = 0;
    int result = create_studio_system(&ambience.system, &core, 32, &amb_fallback);
    if (amb_fallback) auto_nosound_fallback = 1;
    if (!result) result = FMOD_System_Set3DSettings(core, 32, 16, 1);
    if (!result) result = load_bank_into(ambience.system, ambience.banks, stock_bank_index("Master Bank.strings.bank"));
    if (!result) result = load_bank_into(ambience.system, ambience.banks, stock_bank_index("Master Bank.bank"));
    if (!result) result = load_bank_into(ambience.system, ambience.banks, stock_bank_index("ambience.bank"));
    if (!result) result = FMOD_Studio_System_GetBus(ambience.system, "bus:/", &ambience.root);
    if (!result) result = FMOD_Studio_System_GetBus(ambience.system, "bus:/ambient", &ambience.bus);
    if (!result) result = FMOD_Studio_Bus_SetVolume(ambience.root, ambience_gain * output_volume);
    if (!result) result = FMOD_Studio_Bus_SetPaused(ambience.bus, paused);
    if (!result) result = FMOD_Studio_System_SetListenerAttributes(ambience.system, 0, &listener, NULL);
    if (!result && measure_output) result = setup_meter(core, &ambience.meter);
    if (!result) result = sync_ambience_underwater();
    if (result) ambience_error("initialize", result);
    return result;
}

static int set_music_reverb(float intensity, float gain) {
    if (!music_reverb_bus) return FMOD_ERR_EVENT_NOTFOUND;
    music_reverb_state next = music_reverb;
    const int needs_instance = !next.instance;
    int result = 0;
    if (needs_instance) {
        const int bank_result = load_bank(stock_bank_index("music.bank"));
        handle description;
        result = FMOD_Studio_System_GetEvent(studio_system, "event:/music_reverb", &description);
        if (result) return bank_result ? bank_result : result;
        result = find_local_parameter(description, "intensity", &next.intensity);
        if (result) return result;
        if (!next.intensity.data1 && !next.intensity.data2) return FMOD_ERR_EVENT_NOTFOUND;
        result = FMOD_Studio_EventDescription_CreateInstance(description, &next.instance);
        if (result) return result;
    }

    const int changes_root = !main_mix_audible && ((music_reverb.gain > 0) != (gain > 0));
    result = update_parameter(next.instance, next.intensity, intensity);
    if (!result) result = FMOD_Studio_Bus_SetVolume(music_reverb_bus, gain);
    if (!result && changes_root) result = FMOD_Studio_Bus_SetVolume(root_bus, gain > 0 ? 1.f : 0.f);
    if (!result && needs_instance) result = FMOD_Studio_EventInstance_Start(next.instance);
    if (result) {
        if (needs_instance) release_instance(next.instance);
        else update_parameter(next.instance, next.intensity, music_reverb.intensity_value);
        FMOD_Studio_Bus_SetVolume(music_reverb_bus, music_reverb.gain);
        if (changes_root) FMOD_Studio_Bus_SetVolume(root_bus, music_reverb.gain > 0 ? 1.f : 0.f);
        return result;
    }
    next.intensity_value = intensity;
    next.gain = gain;
    music_reverb = next;
    return 0;
}

static void close_music_reverb(void) {
    if (!music_reverb.instance) return;
    FMOD_Studio_EventInstance_Stop(music_reverb.instance, FMOD_STUDIO_STOP_IMMEDIATE);
    release_instance(music_reverb.instance);
    music_reverb = (music_reverb_state){0};
}

typedef struct { const char *name; float value; } initial_parameter;

static int voice_limit(handle event) {
    event_user_property property;
    if (FMOD_Studio_EventDescription_GetUserProperty(event, "stealing_policy_custom", &property) ||
        property.type != FMOD_STUDIO_USER_PROPERTY_TYPE_FLOAT ||
        !isfinite(property.value.floating) || property.value.floating <= 0)
        return 0;
    return (int)roundf(fminf(property.value.floating, MAX_TRACKED_VOICES));
}

static float listener_distance(float x, float y) {
    float dx = x - listener.position.x;
    float dy = y - listener.position.y;
    return sqrtf(dx * dx + dy * dy);
}

/* The native event gate compares distances to the listener. */
static int should_start(handle event, int limit, uint32_t frame, float x, float y, tracked_voice **victim) {
    float distance = listener_distance(x, y);
    tracked_voice *matching[MAX_TRACKED_VOICES];
    size_t count = 0;
    for (size_t i = 0; i < ARRAYSIZE(voices); ++i) {
        tracked_voice *voice = &voices[i];
        if (voice->stealing_event != event) continue;
        if (frame == voice->start_frame && fabsf(listener_distance(voice->previous_x, voice->previous_y) - distance) < 50.f)
            return 0;
        matching[count++] = voice;
    }
    if (count < (size_t)limit) return 1;

    float minimum, maximum;
    int length_ms;
    if (FMOD_Studio_EventDescription_GetMinimumDistance(event, &minimum) ||
        FMOD_Studio_EventDescription_GetMaximumDistance(event, &maximum) ||
        FMOD_Studio_EventDescription_GetLength(event, &length_ms))
        return 1;
    float span = maximum - minimum;
    float duration = length_ms > 0 ? (length_ms / 1000.f) : 0.f;
    float lowest = FLT_MAX;
    for (size_t i = 0; i < count; ++i) {
        tracked_voice *voice = matching[i];
        float away = span > 1e-6f ? (listener_distance(voice->previous_x, voice->previous_y) - minimum) / span : 0.f;
        if (away < 0.f) away = 0.f;
        else if (away > 1.f) away = 1.f;
        float elapsed = duration > 0.f ? ((int32_t)(frame - voice->start_frame) / 60.f) / duration : 1.f;
        if (elapsed < 0.f) elapsed = 0.f;
        else if (elapsed > 1.f) elapsed = 1.f;
        float score = (1.f - elapsed) * sqrtf(1.f - away) * voice->volume;
        if (score < lowest || !*victim) {
            lowest = score;
            *victim = voice;
        }
    }
    return 1;
}

static void steal_voice(tracked_voice *voice) {
    if (FMOD_Studio_EventInstance_Stop(voice->instance, FMOD_STUDIO_STOP_ALLOWFADEOUT))
        FMOD_Studio_EventInstance_Stop(voice->instance, FMOD_STUDIO_STOP_IMMEDIATE);
    release_instance(voice->instance);
    if (voice->id) write_reply("VOICE_END\t%lu\n", (unsigned long)voice->id);
    *voice = (tracked_voice){0};
}

static void play(uint32_t request, int bank_index, const char *event_path, float x, float y, uint32_t voice_id,
                 const initial_parameter *parameters, size_t parameter_count, int request_range, int resume_only,
                 int music_preroll, uint32_t audio_frame) {
    if (voice_id && find_voice(voice_id)) { error(request, "voice-exists", -1); return; }

    const int is_ambience = voice_id && !music_preroll && !strcmp(event_path, "event:/ambience");
    if (is_ambience) {
        int result = open_ambience();
        if (result) { error(request, "ambience-initialize", result); return; }
    }
    /* Noita uses the bank as a load hint and then resolves the event in the same Studio system. */
    const int bank_result = is_ambience ? 0 : load_bank(bank_index);
    handle description;
    int result = FMOD_Studio_System_GetEvent(is_ambience ? ambience.system : studio_system, event_path, &description);
    if (result) {
        error(request, bank_result ? "bank" : "event", bank_result ? bank_result : result);
        return;
    }
    if (resume_only || !voice_id) {
        int one_shot;
        result = FMOD_Studio_EventDescription_IsOneshot(description, &one_shot);
        if (result) { error(request, "event-mode", result); return; }
        if (resume_only && one_shot) {
            write_reply("SKIP\t%lu\n", (unsigned long)request);
            return;
        }
        if (!voice_id && !one_shot) { error(request, "event-loop", -1); return; }
    }

    const int limit = audio_frame && listener_registered && !is_ambience ? voice_limit(description) : 0;
    if (limit > 0) {
        tracked_voice *victim = NULL;
        if (!should_start(description, limit, audio_frame, x, y, &victim)) {
            write_reply("SKIP\t%lu\n", (unsigned long)request);
            return;
        }
        if (victim) steal_voice(victim);
    }
    tracked_voice *slot = voice_id || limit > 0 ? find_voice(0) : NULL;
    if (voice_id && !slot) { error(request, "voice-capacity", -1); return; }
    tracked_voice voice = { .id = voice_id, .stealing_event = limit > 0 ? description : NULL, .start_frame = audio_frame,
                            .volume = 1.f, .previous_x = x, .previous_y = y, .is_ambience = is_ambience,
                            .is_underwater = voice_id && !music_preroll && !strcmp(event_path, "event:/fx/fx_underwater"),
                            .owns_music = music_preroll, .music_preroll = music_preroll };
    float range = 0;
    if (voice_id) {
        result = find_local_parameter(description, "intensity", &voice.intensity);
        const char *secondary_intensity = !strcmp(event_path, "event:/materials/lava") ? "heavy_intensity" : "intensity2";
        if (!result) result = find_local_parameter(description, secondary_intensity, &voice.intensity2);
        if (!result) result = find_local_parameter(description, "speed", &voice.speed);
        if (!result && request_range) result = find_local_parameter(description, "lowpass", &voice.lowpass);
        if (!result && music_preroll) result = find_local_parameter(description, "energy", &voice.energy);
        if (voice.is_ambience) {
            for (size_t i = 0; i < AMBIENCE_PARAMETERS && !result; ++i)
                result = find_local_parameter(description, ambience_parameter_names[i], &voice.ambience[i]);
        }
        if (result) { error(request, "parameters", result); return; }
        if ((voice.lowpass.data1 || voice.lowpass.data2) &&
            FMOD_Studio_EventDescription_GetMaximumDistance(description, &range) != 0)
            range = 0;
    }
    result = FMOD_Studio_EventDescription_Is3D(description, &voice.three_d);
    if (result) { error(request, "event-mode", result); return; }
    result = FMOD_Studio_EventDescription_CreateInstance(description, &voice.instance);
    if (result) { error(request, "instance", result); return; }
    if (music_preroll) {
        result = FMOD_Studio_EventInstance_SetVolume(voice.instance, 0);
        if (!result)
            result = FMOD_Studio_EventInstance_SetCallback(voice.instance, on_music_timeline,
                                                           MUSIC_TIMELINE_CALLBACKS);
    }
    if (!result && voice.is_ambience && paused)
        result = FMOD_Studio_EventInstance_SetPaused(voice.instance, 1);
    if (!result && voice.three_d) {
        attributes3d at = position(x, y, 0);
        result = FMOD_Studio_EventInstance_Set3DAttributes(voice.instance, &at);
    }
    for (size_t i = 0; !result && i < parameter_count; ++i) {
        parameter_id id = {0};
        result = find_local_parameter(description, parameters[i].name, &id);
        if (!result) result = update_parameter(voice.instance, id, parameters[i].value);
        if (!result && voice.is_underwater && !strcmp(parameters[i].name, "intensity"))
            voice.underwater_intensity = parameters[i].value;
    }
    if (result) error(request, "source", result);
    else {
        result = FMOD_Studio_EventInstance_Start(voice.instance);
        if (result) error(request, "start", result);
        else {
            if (slot) *slot = voice;
            if (isfinite(range) && range > 0)
                write_reply("LOOP_RANGE\t%lu\t%.9g\n", (unsigned long)request, range);
            else
                write_reply("OK\t%lu\n", (unsigned long)request);
            if (music_preroll) write_music_metadata(description, voice_id);
            if (voice.is_underwater) ambience_error("underwater start", sync_ambience_underwater());
        }
    }
    if (result || !slot) {
        detach_music_callback(&voice);
        release_instance(voice.instance);
    }
}

static void update_voice(uint32_t request, uint32_t id, float x, float y, float volume,
                         const float *intensity, const float *intensity2, const float *speed, const float *lowpass) {
    tracked_voice *voice = find_voice(id);
    if (!voice) { error(request, "voice-not-found", -1); return; }

    int result = 0;
    if (voice->three_d) {
        attributes3d at = position(x, y, 0);
        /* The native source submitter uses one update's displacement in Noita pixels. */
        at.velocity.x = x - voice->previous_x;
        at.velocity.y = y - voice->previous_y;
        result = FMOD_Studio_EventInstance_Set3DAttributes(voice->instance, &at);
        if (!result) {
            voice->previous_x = x;
            voice->previous_y = y;
        }
    }
    if (!result) {
        result = FMOD_Studio_EventInstance_SetVolume(voice->instance, volume);
        if (!result) voice->volume = volume;
    }
    if (!result && intensity) result = update_parameter(voice->instance, voice->intensity, *intensity);
    if (!result && intensity2) result = update_parameter(voice->instance, voice->intensity2, *intensity2);
    if (!result && speed) result = update_parameter(voice->instance, voice->speed, *speed);
    if (!result && lowpass) result = update_parameter(voice->instance, voice->lowpass, *lowpass);
    if (result) error(request, "voice-update", result);
    else {
        write_reply("OK\t%lu\n", (unsigned long)request);
        if (voice->is_underwater && intensity && voice->underwater_intensity != *intensity) {
            voice->underwater_intensity = *intensity;
            ambience_error("underwater update", sync_ambience_underwater());
        }
    }
}

static void stop_voice(uint32_t request, uint32_t id) {
    tracked_voice *slot = find_voice(id);
    if (slot) {
        handle instance = slot->instance;
        const int underwater = slot->is_underwater;
        detach_music_callback(slot);
        // Stop retires this identity even while the released FMOD instance fades.
        *slot = (tracked_voice){0};
        int result = FMOD_Studio_EventInstance_Stop(instance, FMOD_STUDIO_STOP_ALLOWFADEOUT);
        if (result) FMOD_Studio_EventInstance_Stop(instance, FMOD_STUDIO_STOP_IMMEDIATE);
        int released = release_instance(instance);
        if (underwater) ambience_error("underwater stop", sync_ambience_underwater());
        if (result || released) { error(request, result ? "voice-stop" : "voice-release", result ? result : released); return; }
    }
    write_reply("OK\t%lu\n", (unsigned long)request);
}

static int poll_voices(void) {
    // Only called after Studio_Update, so a just-started instance cannot be retired before
    // FMOD first observes its start command.
    for (unsigned i = 0; i < ARRAYSIZE(voices) && active; ++i) {
        tracked_voice *slot = &voices[i];
        if (!slot->instance) continue;

        int state;
        int result = FMOD_Studio_EventInstance_GetPlaybackState(slot->instance, &state);
        if (result) {
            if (slot->is_ambience) { ambience_error("voice state", result); continue; }
            error(0, "voice-state", result);
            return 0;
        }
        if (slot->music_preroll && (state == FMOD_STUDIO_PLAYBACK_PLAYING || state == FMOD_STUDIO_PLAYBACK_SUSTAINING)) {
            int position_ms = 0;
            result = FMOD_Studio_EventInstance_GetTimelinePosition(slot->instance, &position_ms);
            if (result) { error(0, "music-timeline", result); return 0; }
            if (position_ms > 0) {
                slot->music_preroll = 0;
                write_reply("MUSIC_READY\t%lu\n", (unsigned long)slot->id);
            }
        }
        if (state != FMOD_STUDIO_PLAYBACK_STOPPED) continue;

        detach_music_callback(slot);
        result = release_instance(slot->instance);
        if (result) {
            if (slot->is_ambience) { ambience_error("voice release", result); continue; }
            error(0, "voice-release", result);
            return 0;
        }
        uint32_t ended = slot->id;
        const int underwater = slot->is_underwater;
        *slot = (tracked_voice){0};
        if (ended) write_reply("VOICE_END\t%lu\n", (unsigned long)ended);
        if (underwater) ambience_error("underwater end", sync_ambience_underwater());
    }
    return 1;
}

static int ready(int metering) {
    int result;
#define CHECK(expr, stage) do { result = (expr); if (result) { error(0, stage, result); return 0; } } while (0)
    measure_output = metering;
    handle core_system = NULL;
    CHECK(create_studio_system(&studio_system, &core_system, 128, &auto_nosound_fallback), "initialize");
    unsigned version;
    CHECK(FMOD_System_GetVersion(core_system, &version), "version");
    CHECK(FMOD_System_Set3DSettings(core_system, 32, 16, 1), "3d-settings");

    CHECK(load_bank(stock_bank_index("Master Bank.strings.bank")), "strings");
    CHECK(load_bank(stock_bank_index("Master Bank.bank")), "master");
    /* Load the spell attack and explosion banks before reporting ready. play() retries optional banks on demand. */
    (void)load_bank(stock_bank_index("projectiles.bank"));
    (void)load_bank(stock_bank_index("explosion.bank"));
    CHECK(FMOD_Studio_System_GetBus(studio_system, "bus:/", &root_bus), "root-bus");
    for (size_t i = 0; i < MIX_BUS_COUNT; ++i)
        CHECK(FMOD_Studio_System_GetBus(studio_system, mix_bus_names[i], &mix_buses[i]), "mix-bus");
    if (FMOD_Studio_System_GetBus(studio_system, "bus:/music_reverb", &music_reverb_bus) ||
        FMOD_Studio_Bus_SetVolume(music_reverb_bus, 0))
        music_reverb_bus = NULL;
    listener = position(0, 0, -60);
    CHECK(FMOD_Studio_System_SetListenerAttributes(studio_system, 0, &listener, NULL), "listener");
    if (metering) CHECK(setup_meter(core_system, &meter_dsp), "test-meter");
    CHECK(FMOD_Studio_System_Update(studio_system), "update");
    write_reply("READY\t1\t0x%08x\n", version);
#undef CHECK
    return active;
}

static uint32_t request_id(const char *value) {
    uint64_t id = 0;
    if (!value || !*value) return 0;
    for (const char *c = value; *c; ++c) {
        if (*c < '0' || *c > '9') return 0;
        id = id * 10 + (unsigned)(*c - '0');
        if (id > UINT32_MAX) return 0;
    }
    return (uint32_t)id;
}

static int decimal_number(const char *text, float min, float max, float *value) {
    if (!*text) return 0;
    for (const char *c = text; *c; ++c) {
        if ((*c < '0' || *c > '9') && *c != '.' && *c != 'e' && *c != 'E' && *c != '-' && *c != '+')
            return 0;
    }
    char *end;
    errno = 0;
    float number = strtof(text, &end);
    if (errno == ERANGE || *end || !isfinite(number) || number < min || number > max) return 0;
    *value = number;
    return 1;
}

static void dispatch(char *line) {
    char *args[3 + AMBIENCE_PARAMETERS] = {line};
    size_t count = 1;
    for (char *c = line; *c; ++c) {
        if (*c == '\t') {
            *c = 0;
            if (count == ARRAYSIZE(args)) { error(request_id(args[1]), "arguments", -1); return; }
            args[count++] = c + 1;
        }
    }
    uint32_t request = request_id(args[1]);
    if (!request) { error(0, "request", -1); return; }

    float x, y, z, volume, intensity, intensity2, speed, lowpass;
    int result;
    const char *stage = args[0];
    const int blast = !strcmp(stage, "BLAST");
    const int impact = !strcmp(stage, "IMPACT");
    const int resume_only = !strcmp(stage, "LOOP_RESUME");
    const int range_start = resume_only || !strcmp(stage, "LOOP_START");
    const int music_start = !strcmp(stage, "MUSIC_START");
    const int component_start = !strcmp(stage, "START");
    const int has_parameters = blast || impact;
    uint32_t audio_frame = 0;
    if ((has_parameters || component_start || !strcmp(stage, "PLAY")) && args[count - 1][0] == '@') {
        audio_frame = request_id(args[count - 1] + 1);
        if (!audio_frame) { error(request, "audio-frame", -1); return; }
        --count;
    }
    if (has_parameters || !strcmp(stage, "PLAY")) {
        float first = 0, second = 0;
        int bank_index = count == (has_parameters ? 8u : 6u) ? stock_bank_index(args[2]) : -1;
        if (bank_index >= 0 && valid_event(args[3]) &&
            decimal_number(args[4], -MAX_COORDINATE, MAX_COORDINATE, &x) &&
            decimal_number(args[5], -MAX_COORDINATE, MAX_COORDINATE, &y) &&
            (!has_parameters || (decimal_number(args[6], 0, FLT_MAX, &first) &&
                                 decimal_number(args[7], 0, FLT_MAX, &second)))) {
            initial_parameter parameters[] = { {impact ? "intensity" : "size", first},
                                               {impact ? "size" : "liquid_amount", second} };
            size_t parameter_count = impact || (blast && second > 0) ? 2 : blast ? 1 : 0;
            play(request, bank_index, args[3], x, y, 0, parameters, parameter_count, 0, 0, 0, audio_frame);
            return;
        }
    } else if ((music_start && count == 7) ||
               ((range_start || component_start) && (count == 7 || count == 8))) {
        uint32_t id = request_id(args[2]);
        int bank_index = stock_bank_index(args[3]);
        if (id && bank_index >= 0 && valid_event(args[4]) &&
            decimal_number(args[5], -MAX_COORDINATE, MAX_COORDINATE, &x) &&
            decimal_number(args[6], -MAX_COORDINATE, MAX_COORDINATE, &y) &&
            (count == 7 || decimal_number(args[7], 0, FLT_MAX, &intensity))) {
            initial_parameter parameter = { "intensity", count == 8 ? intensity : 0 };
            play(request, bank_index, args[4], x, y, id, &parameter, count == 8 ? 1 : 0,
                 range_start, resume_only, music_start, audio_frame);
            return;
        }
    } else if (!strcmp(args[0], "UPDATE") && count >= 8 && count <= 10) {
        uint32_t id = request_id(args[2]);
        const int write_intensity = strcmp(args[6], "-") != 0;
        const int write_intensity2 = strcmp(args[7], "-") != 0;
        const int write_speed = count >= 9 && strcmp(args[8], "-") != 0;
        const int write_lowpass = count == 10 && strcmp(args[9], "-") != 0;
        if (id &&
            decimal_number(args[3], -MAX_COORDINATE, MAX_COORDINATE, &x) &&
            decimal_number(args[4], -MAX_COORDINATE, MAX_COORDINATE, &y) &&
            decimal_number(args[5], 0, 1, &volume) &&
            (!write_intensity || decimal_number(args[6], -FLT_MAX, FLT_MAX, &intensity)) &&
            (!write_intensity2 || decimal_number(args[7], -FLT_MAX, FLT_MAX, &intensity2)) &&
            (!write_speed || decimal_number(args[8], 0, FLT_MAX, &speed)) &&
            (!write_lowpass || decimal_number(args[9], 0, 1, &lowpass))) {
            update_voice(request, id, x, y, volume,
                         write_intensity ? &intensity : NULL,
                         write_intensity2 ? &intensity2 : NULL,
                         write_speed ? &speed : NULL,
                         write_lowpass ? &lowpass : NULL);
            return;
        }
    } else if (!strcmp(stage, "MUSIC_CHECK") && count == 3 && valid_event(args[2])) {
        check_music(request, args[2]);
        return;
    } else if (!strcmp(stage, "MUSIC_PICK") && count == 4 && valid_music_region(args[2]) &&
               (!strcmp(args[3], "-") || valid_event(args[3]))) {
        pick_music(request, args[2], args[3]);
        return;
    } else if (!strcmp(stage, "MUSIC_REVERB") && count == 4) {
        if (decimal_number(args[2], 0, 1, &intensity) && decimal_number(args[3], 0, 1, &volume)) {
            if (!music_reverb.instance && !intensity && !volume) {
                write_reply("OK\t%lu\n", (unsigned long)request);
                return;
            }
            result = set_music_reverb(intensity, volume);
            if (result) error(request, "music-reverb", result);
            else write_reply("MUSIC_REVERB_APPLIED\t%lu\n", (unsigned long)request);
            return;
        }
    } else if (!strcmp(stage, "MUSIC_GAIN") && count == 4) {
        const tracked_voice *voice = find_voice(request_id(args[2]));
        if (voice && voice->id && decimal_number(args[3], 0, 1, &volume)) {
            result = FMOD_Studio_EventInstance_SetVolume(voice->instance, volume);
            stage = "music-gain";
            goto reply;
        }
    } else if (!strcmp(stage, "MUSIC_MIX") && (count == 5 || count == 6)) {
        const tracked_voice *voice = find_voice(request_id(args[2]));
        float energy;
        if (voice && voice->id && decimal_number(args[3], 0, 1, &volume) &&
            (!strcmp(args[4], "0") || !strcmp(args[4], "1")) &&
            (count == 5 || decimal_number(args[5], 0, 1, &energy))) {
            result = FMOD_Studio_EventInstance_SetVolume(voice->instance, volume);
            if (!result) result = FMOD_Studio_EventInstance_SetPaused(voice->instance, args[4][0] == '1');
            if (!result && count == 6 && (voice->energy.data1 || voice->energy.data2)) {
                result = update_parameter(voice->instance, voice->energy, energy);
                if (!result) {
                    write_reply("MUSIC_ENERGY\t%lu\n", (unsigned long)request);
                    return;
                }
            }
            goto reply;
        }
    } else if (!strcmp(stage, "AMBIENCE") && count == 3 + AMBIENCE_PARAMETERS) {
        tracked_voice *voice = find_voice(request_id(args[2]));
        if (!voice || !voice->id || !voice->is_ambience) { error(request, "ambience-source", -1); return; }
        float parameters[AMBIENCE_PARAMETERS];
        for (size_t i = 0; i < AMBIENCE_PARAMETERS; ++i) {
            float min = i <= AMBIENCE_LAYERS || i == AMBIENCE_LAYERS + 2 ? -1 : 0;
            float max = i < AMBIENCE_LAYERS ? 2 : 1;
            if (!decimal_number(args[3 + i], min, max, &parameters[i])) {
                error(request, "ambience-parameters", -1);
                return;
            }
        }
        result = 0;
        for (size_t i = 0; i < AMBIENCE_PARAMETERS && !result; ++i)
            result = update_parameter(voice->instance, voice->ambience[i], parameters[i]);
        stage = "ambience-update";
        goto reply;
    } else if (!strcmp(args[0], "STOP") && count == 3) {
        uint32_t id = request_id(args[2]);
        if (id) {
            stop_voice(request, id);
            return;
        }
    } else if (!strcmp(args[0], "LISTENER")) {
        if (count == 5 &&
            decimal_number(args[2], -MAX_COORDINATE, MAX_COORDINATE, &x) &&
            decimal_number(args[3], -MAX_COORDINATE, MAX_COORDINATE, &y) &&
            decimal_number(args[4], -MAX_COORDINATE, MAX_COORDINATE, &z)) {
            attributes3d at = position(x, y, z);
            result = FMOD_Studio_System_SetListenerAttributes(studio_system, 0, &at, NULL);
            if (!result) {
                listener = at;
                listener_registered = 1;
                if (ambience.system)
                    ambience_error("listener", FMOD_Studio_System_SetListenerAttributes(ambience.system, 0, &listener, NULL));
            }
            stage = "listener";
            goto reply;
        }
    } else if (!strcmp(args[0], "VOLUME")) {
        if (count == 3 && decimal_number(args[2], 0, 1, &volume)) {
            result = FMOD_Studio_Bus_SetVolume(root_bus, volume);
            if (!result) {
                output_volume = volume;
                if (ambience.system)
                    ambience_error("volume", FMOD_Studio_Bus_SetVolume(ambience.root, ambience_gain * output_volume));
            }
            stage = "volume";
            goto reply;
        }
    } else if (!strcmp(stage, "MIX") && count == 5) {
        float effects, background, music;
        if (decimal_number(args[2], 0, 1, &effects) && decimal_number(args[3], 0, 1, &background) &&
            decimal_number(args[4], 0, 1, &music)) {
            // These are the original volume controls after the environment event has
            // moved to its own mixer. Game/Lowpass remain the original pause targets.
            const size_t buses[] = {EFFECTS_REVERB, EFFECTS_UI, MUSIC, MUSIC_INTRO};
            const float gains[] = {effects, effects, music, music};
            result = 0;
            for (size_t i = 0; i < ARRAYSIZE(buses) && !result; ++i)
                result = FMOD_Studio_Bus_SetVolume(mix_buses[buses[i]], gains[i]);
            const int audible = effects > 0 || music > 0;
            if (!result)
                result = FMOD_Studio_Bus_SetVolume(root_bus, audible || music_reverb.gain > 0 ? 1.f : 0.f);
            if (!result) {
                main_mix_audible = audible;
                output_volume = 1.f;
                ambience_gain = background;
                if (ambience.system)
                    ambience_error("mix", FMOD_Studio_Bus_SetVolume(ambience.root, ambience_gain));
            }
            stage = "mix";
            goto reply;
        }
    } else if (!strcmp(stage, "PAUSE") && count == 3) {
        if (!strcmp(args[2], "0") || !strcmp(args[2], "1")) {
            const size_t paused_buses[] = {EFFECTS_GAME, EFFECTS_LOWPASS, AMBIENT, MUSIC};
            const int pause = args[2][0] - '0';
            result = 0;
            for (size_t i = 0; i < ARRAYSIZE(paused_buses) && !result; ++i)
                result = FMOD_Studio_Bus_SetPaused(mix_buses[paused_buses[i]], pause);
            if (!result && music_reverb_bus)
                result = FMOD_Studio_Bus_SetPaused(music_reverb_bus, pause);
            if (!result) {
                paused = pause;
                if (ambience.system) {
                    int background_result = FMOD_Studio_Bus_SetPaused(ambience.bus, pause);
                    for (size_t i = 0; i < ARRAYSIZE(voices) && !background_result; ++i)
                        if (voices[i].id && voices[i].is_ambience)
                            background_result = FMOD_Studio_EventInstance_SetPaused(voices[i].instance, pause);
                    ambience_error("pause", background_result);
                }
            }
            stage = "pause";
            goto reply;
        }
    } else if (!strcmp(args[0], "DEVICES") && count == 2) {
        query_devices(request);
        return;
    } else if (!strcmp(args[0], "DRIVER") && !measure_output && count == 3) {
        int nosound = 0, target_driver = -1, valid = 0;
        if (!strcmp(args[2], "default")) {
            valid = 1;
        } else if (!strcmp(args[2], "nosound")) {
            nosound = 1;
            valid = 1;
        } else if (args[2][0] >= '0' && args[2][0] <= '9') {
            uint64_t parsed = 0;
            valid = 1;
            for (const char *c = args[2]; *c; ++c) {
                if (*c < '0' || *c > '9' || parsed > 1024) { valid = 0; break; }
                parsed = parsed * 10 + (unsigned)(*c - '0');
            }
            if (valid) target_driver = (int)parsed;
        }
        if (valid) {
            int degraded = 0;
            result = apply_core_driver(studio_system, nosound, target_driver, &degraded);
            if (!result) {
                requested_nosound = nosound;
                requested_driver = nosound ? -1 : target_driver;
                auto_nosound_fallback = degraded;
                if (ambience.system) {
                    int amb_degraded = 0;
                    int amb_err = apply_core_driver(ambience.system, nosound, target_driver, &amb_degraded);
                    ambience_error("driver", amb_err);
                    if (!nosound && (amb_err || amb_degraded)) {
                        auto_nosound_fallback = 1;
                        last_output_probe_ms = GetTickCount64();
                    }
                }
            }
            stage = "driver";
            goto reply;
        }
    } else if (!strcmp(args[0], "QUIT") && count == 2) {
        write_reply("OK\t%lu\n", (unsigned long)request);
        active = 0;
        return;
    } else if (!strcmp(args[0], "METER") && meter_dsp && count == 2) {
        write_reply("METER\t%lu\t%u\t%u\t%.9g\n", (unsigned long)request, meter_blocks, meter_audible, meter_peak);
        meter_blocks = meter_audible = 0;
        meter_peak = 0;
        return;
    } else if (!strcmp(stage, "MUSIC_REVERB_STATE") && meter_dsp && count == 2) {
        float requested = 0, applied = 0, gain = 0, final_gain = 0;
        if (music_reverb.instance)
            result = FMOD_Studio_EventInstance_GetParameterByID(music_reverb.instance, music_reverb.intensity,
                                                                &requested, &applied);
        else result = 0;
        if (!result && music_reverb_bus)
            result = FMOD_Studio_Bus_GetVolume(music_reverb_bus, &gain, &final_gain);
        if (result) error(request, "test-music-reverb", result);
        else write_reply("MUSIC_REVERB_STATE\t%lu\t%d\t%.9g\t%.9g\t%.9g\t%.9g\n",
                         (unsigned long)request, music_reverb.instance != NULL, requested, applied, gain, final_gain);
        return;
    } else if (!strcmp(args[0], "POSE") && meter_dsp && count == 3) {
        const tracked_voice *voice = find_voice(request_id(args[2]));
        if (!voice || !voice->id || !voice->three_d) { error(request, "test-source", -1); return; }
        attributes3d at;
        result = FMOD_Studio_EventInstance_Get3DAttributes(voice->instance, &at);
        if (result) error(request, "test-pose", result);
        else write_reply("POSE\t%lu\t%.9g\t%.9g\t%.9g\t%.9g\t%.9g\t%.9g\n", (unsigned long)request,
                         at.position.x, at.position.y, at.position.z, at.velocity.x, at.velocity.y, at.velocity.z);
        return;
    } else if (!strcmp(args[0], "LOWPASS") && meter_dsp && count == 3) {
        const tracked_voice *voice = find_voice(request_id(args[2]));
        if (!voice || !(voice->lowpass.data1 || voice->lowpass.data2)) { error(request, "test-source", -1); return; }
        float applied;
        result = FMOD_Studio_EventInstance_GetParameterByID(voice->instance, voice->lowpass, &lowpass, &applied);
        if (result) error(request, "test-lowpass", result);
        else write_reply("LOWPASS\t%lu\t%.9g\t%.9g\n", (unsigned long)request, lowpass, applied);
        return;
    }

    error(request, "arguments", -1);
    return;
reply:
    if (result) error(request, stage, result);
    else write_reply("OK\t%lu\n", (unsigned long)request);
}

static int measure_peak(handle dsp, float *peak) {
    if (!dsp) return 0;
    metering_info meter = {0};
    if (FMOD_DSP_GetMeteringInfo(dsp, NULL, &meter) || meter.channels < 0 || meter.channels > 32 || meter.numsamples <= 0) return 0;
    for (short i = 0; i < meter.channels; ++i)
        if (meter.peak[i] > *peak) *peak = meter.peak[i];
    return 1;
}

static void meter_update(void) {
    if (!meter_dsp) return;
    float peak = 0;
    // Report the larger native peak for each tick. The output device does the
    // actual summation and the test protocol counts one tick as one block.
    int primary_block = measure_peak(meter_dsp, &peak);
    int ambience_block = measure_peak(ambience.meter, &peak);
    if (!primary_block && !ambience_block) return;
    ++meter_blocks;
    if (peak > 0.00001f) ++meter_audible;
    if (peak > meter_peak) meter_peak = peak;
}

static int run(HANDLE input) {
    char line[MAX_LINE + 1];
    size_t length = 0;
    int dropping = 0;
    while (active) {
        DWORD queued;
        if (!PeekNamedPipe(input, NULL, 0, NULL, &queued, NULL)) {
            DWORD code = GetLastError();
            if (code == ERROR_BROKEN_PIPE || code == ERROR_PIPE_NOT_CONNECTED || code == ERROR_NO_DATA) return 0;
            error(0, "read-pipe", (int)code);
            return 2;
        }
        if (queued) {
            char data[2048];
            DWORD got;
            DWORD want = queued < sizeof(data) ? queued : sizeof(data);
            if (!ReadFile(input, data, want, &got, NULL)) {
                DWORD code = GetLastError();
                if (code == ERROR_BROKEN_PIPE || code == ERROR_PIPE_NOT_CONNECTED || code == ERROR_NO_DATA) return 0;
                error(0, "read-pipe", (int)code);
                return 2;
            }
            if (!got) return 0;
            for (DWORD i = 0; i < got && active; ++i) {
                unsigned char byte = (unsigned char)data[i];
                if (byte == '\n') {
                    if (dropping) error(0, "frame", -1);
                    else {
                        if (length && line[length - 1] == '\r') --length;
                        line[length] = 0;
                        dispatch(line);
                    }
                    dropping = 0;
                    length = 0;
                } else if (!dropping) {
                    if (length >= MAX_LINE || (byte < 32 && byte != '\t' && byte != '\r') || byte == 127)
                        dropping = 1;
                    else line[length++] = (char)byte;
                }
            }
        }
        if (!active) break;
        probe_output_recovery();
        int result = FMOD_Studio_System_Update(studio_system);
        if (result) { error(0, "update", result); return 3; }
        if (ambience.system) ambience_error("update", FMOD_Studio_System_Update(ambience.system));
        if (!poll_music_timeline() || !poll_voices()) return 3;
        meter_update();
        Sleep(8);
    }
    return 0;
}

int wmain(int argc, wchar_t **argv) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    const int metering = (argc == 3 && !wcscmp(argv[2], L"--meter"));
    if ((argc != 2 && !metering) || !absolute_path(argv[1])) {
        error(0, "absolute-install-root", -1);
        return 1;
    }
    DWORD length = GetFullPathNameW(argv[1], MAX_PATH_CHARS, install_root, NULL);
    if (!length || length >= MAX_PATH_CHARS) {
        error(0, "install-root", -1);
        return 1;
    }
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    if (input == INVALID_HANDLE_VALUE || !input || GetFileType(input) != FILE_TYPE_PIPE) {
        error(0, "stdin-pipe", -1);
        return 1;
    }

    int result = 2;
    srand((unsigned)GetTickCount64());
    if (load_api() && ready(metering)) result = run(input);
    int ambience_released = close_ambience();
    if (ambience_released) {
        fprintf(stderr, "ambience system release returned %d\n", ambience_released);
        if (!result) result = 3;
    }
    if (studio_system) {
        for (size_t i = 0; i < ARRAYSIZE(voices); ++i)
            detach_music_callback(&voices[i]);
        close_music_reverb();
        int released = FMOD_Studio_System_Release(studio_system);
        if (released) {
            fprintf(stderr, "studio system release returned %d\n", released);
            if (!result) result = 3;
        }
    }
    if (studio_dll) FreeLibrary(studio_dll);
    if (core_dll) FreeLibrary(core_dll);
    return result;
}
