// wwe2k16 - says where the game was stuck when the picture froze.
//
// Players report rare freezes of one to several seconds that the logs do not explain ([perf] only gives the longest
// frame). A low-cost thread checks the time of the last presented frame; after kStallMs without one it reads the stack of
// the presenting thread once and logs it. "exe+" offsets are resolved with the linker map of the release.

#include "stall_watch.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <string>
#include <thread>

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

#include <rex/logging.h>

namespace {

constexpr int64_t kStallMs = 1500;
constexpr int kMaxReports = 12;  // per session

std::atomic<int64_t> g_last_present_ms{0};
std::atomic<DWORD> g_present_thread{0};

int64_t NowMs() {
  return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch())
      .count();
}

// SEH-guarded: the thread may run on while its stack is walked.
int WalkStack(CONTEXT walk, uint64_t* out, int max) {
  int n = 0;
  __try {
    while (n < max && walk.Rip) {
      out[n++] = walk.Rip;
      DWORD64 image_base = 0;
      PRUNTIME_FUNCTION entry = RtlLookupFunctionEntry(walk.Rip, &image_base, nullptr);
      if (!entry) break;
      PVOID handler_data = nullptr;
      DWORD64 establisher = 0;
      RtlVirtualUnwind(UNW_FLAG_NHANDLER, image_base, walk.Rip, entry, &walk, &handler_data, &establisher, nullptr);
    }
  } __except (EXCEPTION_EXECUTE_HANDLER) {
  }
  return n;
}

std::string Describe(uint64_t address) {
  HMODULE module = nullptr;
  char name[MAX_PATH] = "?";
  if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                         reinterpret_cast<LPCSTR>(address), &module) && module) {
    GetModuleFileNameA(module, name, MAX_PATH);
    address -= reinterpret_cast<uint64_t>(module);
  }
  std::string file = name;
  file = file.substr(file.find_last_of("\\/") + 1);
  if (module == GetModuleHandleA(nullptr)) file = "exe";
  char text[MAX_PATH + 24];
  std::snprintf(text, sizeof(text), "%s+%llx", file.c_str(), static_cast<unsigned long long>(address));
  return text;
}

void Report(int64_t stalled_ms) {
  HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, g_present_thread.load());
  if (!thread) return;
  CONTEXT context{};
  context.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
  bool got = false;
  // Nothing is allocated or logged while the thread is suspended: it may hold the lock that would need.
  if (SuspendThread(thread) != static_cast<DWORD>(-1)) {
    got = GetThreadContext(thread, &context) != 0;
    ResumeThread(thread);
  }
  CloseHandle(thread);
  if (!got) return;
  uint64_t frames[24];
  const int n = WalkStack(context, frames, 24);
  std::string stack;
  for (int i = 0; i < n; ++i) stack += (i ? " < " : "") + Describe(frames[i]);
  REXLOG_WARN("[wwe2k16-stall] no frame for {} ms, presenting thread at: {}", stalled_ms, stack);
}

void Watch() {
  int reports = 0;
  int64_t reported_frame = 0;
  while (reports < kMaxReports) {
    std::this_thread::sleep_for(std::chrono::milliseconds(250));
    const int64_t last = g_last_present_ms.load();
    const int64_t stalled = NowMs() - last;
    if (last == 0 || last == reported_frame || stalled < kStallMs) continue;
    Report(stalled);
    reported_frame = last;
    ++reports;
  }
}

}  // namespace

namespace wwe2k16 {

void StallWatchOnPresent() {
  static std::once_flag started;
  std::call_once(started, [] { std::thread(Watch).detach(); });
  g_present_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
  g_last_present_ms.store(NowMs(), std::memory_order_relaxed);
}

}  // namespace wwe2k16
