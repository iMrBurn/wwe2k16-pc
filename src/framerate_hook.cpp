// wwe2k16 - 60 FPS entrances / victory motions / cinematics (title update 3 addresses).
//
// Ported from Banshee's frame_rate.cpp (src_v07/). The late-frame flip hooks (ChooseFlip, GpuInterrupt) belong to the
// Xenos GPU path and are left out: the native renderer paces its own presents.
//
//   0x837A3850      engine timing block: +8 frame rate (60/30, PAL 50/25), +12 hold flag, +28..+64 time steps,
//                   +40 frame length in ms (16 / 33)
//   sub_82B23E80    60 -> 30 (50 -> 25): loads the 30 FPS time steps. Called when an entrance, victory motion, replay or
//                   cinematic camera starts
//   sub_82B23F20    30 -> 60 (25 -> 50), skipped while +12 is set
//   sub_82C29578    D3D present interval setter, `stw r4,14000(r3)`
//
// Environment switches: WWE2K16_KEEP_60=0|1     console 30 FPS in entrances etc. | keep 60 FPS (default)
//                       WWE2K16_30FPS_MATCH=1    30 FPS while a match is loaded, for slow processors (menus stay at 60)
//
// 30 FPS matches: the engine only calls its two switches around scenes, so a match would stay at 60. While a match is
// loaded the 30 FPS timing is loaded from the present tick, and 60 is restored when the match is gone. Forcing 30
// everywhere does not work: the menus count frames and run far slower than real time.

#include "generated_v10/default/wwe2k16_init.h"

#include <atomic>
#include <bit>
#include <cstdint>
#include <cstdlib>
#include <cstring>

#include <rex/cvar.h>
#include <rex/logging.h>
#include <rex/runtime.h>

REXCVAR_DEFINE_BOOL(wwe2k16_short_intro, true, "WWE2K16",
                    "Shorten the timed warning screen shown while the game starts");

namespace {

// Start-up screens (docs/STARTUP_SEQUENCE.md): the number of the current one, 5 = title. The "do not try this at home"
// screen counts down seconds x this frames-per-second value of the timing block, so a low value ends it at once. The
// other screens do not depend on it. Skipping the screens themselves stalls the game: they load what the title needs.
constexpr uint32_t kStartupState = 0x837739DC;
constexpr uint32_t kStateTitle = 5;
constexpr uint32_t kTicksPerSecond = 0x837A3850 + 32;

// Once per present until the title is reached, then never again.
void ShortenIntro(uint8_t* base) {
  static bool done = false;
  static uint32_t original = 0;
  if (done || !REXCVAR_GET(wwe2k16_short_intro)) return;
  if (REX_LOAD_U32(kStartupState) >= kStateTitle) {
    if (original) REX_STORE_U32(kTicksPerSecond, original);
    done = true;
    return;
  }
  const uint32_t current = REX_LOAD_U32(kTicksPerSecond);
  const float value = std::bit_cast<float>(current);
  if (value != 60.0f && value != 50.0f) return;  // not set up yet, or already shortened
  original = current;
  REX_STORE_U32(kTicksPerSecond, std::bit_cast<uint32_t>(value / 10.0f));
}

constexpr uint32_t kTimingBlock = 0x837A3850;
constexpr uint32_t kFrameRate = kTimingBlock + 8;

bool Keep60() {
  static const bool enabled = [] {
    const char* value = std::getenv("WWE2K16_KEEP_60");
    return !(value != nullptr && std::strcmp(value, "0") == 0);
  }();
  return enabled;
}

constexpr uint32_t kHoldFlag = kTimingBlock + 12;
// First entry of a table of pointers that the game fills when a match is loaded and clears when it is left: zero in
// the title, main menu and match set-up screens, set in the match and its pause menu (memory compared between them).
constexpr uint32_t kMatchObjects = 0x834E2AB0;

// Set once the present tick runs (native renderer only). Without it nothing would restore 60 after the match, so the
// restore requests are then left alone.
std::atomic<bool> g_ticking{false};

bool Match30() {
  static const bool enabled = [] {
    const char* value = std::getenv("WWE2K16_30FPS_MATCH");
    return value != nullptr && std::strcmp(value, "1") == 0;
  }();
  return enabled;
}

}  // namespace

REX_EXTERN(__imp__sub_82B23E80);
REX_EXTERN(__imp__sub_82B23F20);

// Once per presented guest frame, on the thread that presents.
void Wwe2k16FramerateOnPresent() {
  auto* runtime = rex::Runtime::instance();
  uint8_t* base = runtime ? runtime->virtual_membase() : nullptr;
  if (!base) return;
  g_ticking.store(true, std::memory_order_relaxed);
  ShortenIntro(base);
  if (!Match30() || REX_LOAD_U32(kHoldFlag) != 0) return;
  static bool forced = false;
  const bool in_match = REX_LOAD_U32(kMatchObjects) != 0;
  const uint32_t rate = REX_LOAD_U32(kFrameRate);
  // Both functions are leaves that set every register they use, so a blank context is enough.
  PPCContext ctx{};
  if (in_match && (rate == 60 || rate == 50)) {
    __imp__sub_82B23E80(ctx, base);
    if (!forced) REXLOG_INFO("[wwe2k16-rate] match loaded: 30 FPS timing");
    forced = true;
  } else if (!in_match && forced) {
    __imp__sub_82B23F20(ctx, base);
    REXLOG_INFO("[wwe2k16-rate] match left: back to 60");
    forced = false;
  }
}

// The engine's own switch to 30 FPS. Its animation runs on these time steps (not on wall-clock time), so skipping the
// switch keeps both the display rate and the simulation step at 60: entrances play at normal speed, twice as smooth.
// Forcing only the D3D present interval instead would keep the 1/30 s step: entrances at double speed.
extern "C" REX_FUNC(sub_82B23E80) {
  const uint32_t rate = REX_LOAD_U32(kFrameRate);
  REXLOG_INFO("[wwe2k16-rate] halve request at rate {} ({})", rate, Keep60() && !Match30() ? "suppressed, staying at 60" : "applied");
  if (Keep60() && !Match30()) {
    return;
  }
  __imp__sub_82B23E80(ctx, base);
}

// Logged only: marks the end of a 30 FPS phase in the console behaviour.
extern "C" REX_FUNC(sub_82B23F20) {
  REXLOG_INFO("[wwe2k16-rate] restore request at rate {}", REX_LOAD_U32(kFrameRate));
  // 30 FPS matches: the engine asks for 60 after each scene; stay at 30 while the match is loaded.
  if (Match30() && g_ticking.load(std::memory_order_relaxed) && REX_LOAD_U32(kMatchObjects) != 0) return;
  __imp__sub_82B23F20(ctx, base);
}

// Logged only: one line per change of the game's requested present interval (1 = 60 FPS, 2 = 30 FPS), to see whether any
// path still asks for 30 FPS with the rate held at 60.
extern "C" REX_FUNC(sub_82C29578) {
  static uint32_t last = UINT32_MAX;
  const uint32_t interval = ctx.r4.u32;
  if (interval != last) {
    last = interval;
    REXLOG_INFO("[wwe2k16-interval] game set present interval {} (frame rate {})", interval, REX_LOAD_U32(kFrameRate));
  }
  REX_STORE_U32(ctx.r3.u32 + 14000, interval);
}
