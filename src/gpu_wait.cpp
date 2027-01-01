// wwe2k16 - the game's busy waits, without keeping a processor core busy (title update 3 addresses).
//
// Adapted from src/gpu_wait.cpp of nefariousjosiah's WWE SmackDown vs. Raw ports (GPL-3.0,
// https://github.com/nefariousjosiah/WWE-SVR2007-RECOMP), who found and fixed the same busy wait there.
//
// sub_82C30CA0 is the D3D library's "still waiting?" check: its callers (ring buffer, fence and resource waits) call it
// in a loop until the GPU has caught up. On the Xbox 360 each call rests the hardware thread with 32 db16cyc
// instructions. Recompiled, those do nothing, so the loop runs flat out and the core gets hot for as long as the wait
// lasts: worst in light scenes (menus, superstar select, loading), where the game is done early and waits longest.
//
// A wait first only yields, as most end within microseconds, then sleeps in short steps.

#include "generated_v10/default/wwe2k16_init.h"

#include <chrono>

#include <rex/cvar.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#else
#include <thread>
#endif

REXCVAR_DEFINE_BOOL(wwe2k16_gpu_wait_sleep, true, "WWE2K16",
                    "Sleep in the game's busy waits (GPU, idle worker) instead of keeping a processor core busy");

REX_EXTERN(__imp__sub_82C30CA0);

namespace {

using Clock = std::chrono::steady_clock;

constexpr auto kYieldFirst = std::chrono::microseconds(50);
// The callers' loops come back within a few microseconds; after a longer gap it's a new wait.
constexpr auto kNewWaitGap = std::chrono::microseconds(200);

// About half a millisecond. rex::thread::Sleep does not sleep at all under a millisecond on Windows (Sleep(0)), and a
// plain Sleep(1) can last a whole timer tick, so this uses a high resolution waitable timer.
void ShortRest() {
#ifdef _WIN32
  struct Timer {
    HANDLE handle = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    ~Timer() {
      if (handle) CloseHandle(handle);
    }
  };
  thread_local Timer timer;
  LARGE_INTEGER due;
  due.QuadPart = -5000;  // relative, in 100 ns units
  if (timer.handle && SetWaitableTimer(timer.handle, &due, 0, nullptr, nullptr, FALSE))
    WaitForSingleObject(timer.handle, 2);
  else
    SwitchToThread();  // before Windows 10 1803: no such timer, keep the old behaviour rather than oversleep
#else
  std::this_thread::sleep_for(std::chrono::microseconds(500));
#endif
}

void YieldCore() {  // "Yield" is a windows.h macro
#ifdef _WIN32
  SwitchToThread();
#else
  std::this_thread::yield();
#endif
}

}  // namespace

extern "C" REX_FUNC(sub_82C30CA0) {
  if (REXCVAR_GET(wwe2k16_gpu_wait_sleep)) {
    thread_local Clock::time_point wait_start{};
    thread_local Clock::time_point last_call{};

    const auto now = Clock::now();
    if (now - last_call > kNewWaitGap) wait_start = now;
    if (now - wait_start < kYieldFirst)
      YieldCore();
    else
      ShortRest();
    last_call = Clock::now();
  }
  __imp__sub_82C30CA0(ctx, base);
}

// The same for a worker thread of the game (sub_825060D0): it waits for its event, takes one job from its queue and starts
// over. In a match the event stays signalled with the queue empty, so the wait returns at once and the loop ran about five
// million times a second, a full core for nothing. After a few empty wake-ups in a row, the thread rests a moment.
REX_EXTERN(__imp__sub_82242228);  // wait(handle r3, timeout r4); that loop's call returns to 0x82506124

extern "C" REX_FUNC(sub_82242228) {
  constexpr uint32_t kWorkerLoopReturn = 0x82506124;
  constexpr int kEmptyWakesBeforeRest = 16;  // a normal wake-up finds its job, or finds none once or twice
  if (uint32_t(ctx.lr) != kWorkerLoopReturn || !REXCVAR_GET(wwe2k16_gpu_wait_sleep)) {
    __imp__sub_82242228(ctx, base);
    return;
  }
  const uint32_t worker = ctx.r31.u32;  // the loop keeps its object in r31; +184 is the number of queued jobs
  __imp__sub_82242228(ctx, base);
  thread_local int empty_wakes = 0;
  if (static_cast<int32_t>(REX_LOAD_U32(worker + 184)) > 0)
    empty_wakes = 0;
  else if (empty_wakes < kEmptyWakesBeforeRest)
    ++empty_wakes;
  else
    ShortRest();
}
