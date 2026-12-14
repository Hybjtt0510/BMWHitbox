// BMWSpeed.cpp - process-wide QueryPerformanceCounter speedhack for the Wukong mod.
// v1.8.1: hooks are only installed when a non-1x speed is requested; at 1x the game
// runs through a lock-free fast path that preserves QPC continuity (real time + offset).
// No background rescan thread (it caused periodic hitches). ASCII-only comments.
// v1.8.7: sample the real clock inside the spinlock in HookQPC/SetSpeed. Sampling it
// outside let an older timestamp win the lock after a newer one, rolling g_lastReal
// backwards and duplicating time (visible stutter in slow motion).
// v1.8.8: readers no longer take the global spinlock. Non-1x time is derived from an
// absolute base (baseFake + (real - baseReal) * speed); speed changes are published
// with an epoch/seqlock. This removes per-call lock contention across game/render/audio
// threads while keeping continuity across speed changes.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <intrin.h>
#include <string.h>
#include <math.h>
#include <atomic>

typedef LONG (NTAPI *NtQPCFn)(LARGE_INTEGER*, LARGE_INTEGER*);

static NtQPCFn g_ntQPC = nullptr;
static std::atomic<LONG> g_speedBits{0x3F800000}; // 1.0f
static std::atomic<LONGLONG> g_offset{0};          // 1x timeline: fake = real + offset
static std::atomic<LONGLONG> g_baseReal{0};        // scaled: base at last speed change
static std::atomic<LONGLONG> g_baseFake{0};
static std::atomic<LONG> g_epoch{0};               // even = stable, odd = writer updating
static volatile LONG g_writeLock = 0;              // serializes SetSpeed only
static volatile LONG g_patched = 0;
static __declspec(thread) int t_inHook = 0;

struct InHookGuard
{
    InHookGuard() { t_inHook++; }
    ~InHookGuard() { t_inHook--; }
};

static float BitsToFloat(LONG bits)
{
    float f;
    memcpy(&f, &bits, sizeof(f));
    return f;
}

static LONG FloatToBits(float f)
{
    LONG bits;
    memcpy(&bits, &f, sizeof(bits));
    return bits;
}

static bool IsOneSpeed(float s)
{
    return s >= 0.9999f && s <= 1.0001f;
}

static BOOL WINAPI HookQPC(LARGE_INTEGER* out)
{
    if (!out || !g_ntQPC) return FALSE;

    // Fast path at 1x: no lock, no epoch, no accumulator. The offset preserves QPC
    // continuity after returning from a higher/lower speed.
    float fastSpeed = BitsToFloat(g_speedBits.load(std::memory_order_acquire));
    if (IsOneSpeed(fastSpeed))
    {
        LARGE_INTEGER now;
        if (g_ntQPC(&now, nullptr) < 0) return FALSE;
        out->QuadPart = now.QuadPart + g_offset.load(std::memory_order_relaxed);
        return TRUE;
    }

    // Avoid recursive calls if any system/CRT code loops back into the hook.
    if (t_inHook > 0)
        return (g_ntQPC(out, nullptr) >= 0) ? TRUE : FALSE;
    InHookGuard guard;

    // Seqlock read of the scaled-time state. No global lock is taken. The real QPC
    // sample is read inside the stable window, so the same real time is always mapped
    // through one coherent speed/base pair.
    for (;;)
    {
        LONG e1 = g_epoch.load(std::memory_order_acquire);
        if (e1 & 1)
        {
            _mm_pause();
            continue;
        }

        LARGE_INTEGER now;
        if (g_ntQPC(&now, nullptr) < 0) return FALSE;

        LONG sb = g_speedBits.load(std::memory_order_relaxed);
        LONGLONG off = g_offset.load(std::memory_order_relaxed);
        LONGLONG br = g_baseReal.load(std::memory_order_relaxed);
        LONGLONG bf = g_baseFake.load(std::memory_order_relaxed);

        LONG e2 = g_epoch.load(std::memory_order_acquire);
        if (e1 != e2) continue;

        float speed = BitsToFloat(sb);
        if (IsOneSpeed(speed))
        {
            out->QuadPart = now.QuadPart + off;
            return TRUE;
        }
        if (speed < 0.0001f) speed = 0.0001f;
        if (speed > 20.0f) speed = 20.0f;

        double game = (double)bf + (double)(now.QuadPart - br) * (double)speed;
        out->QuadPart = (LONGLONG)game;
        return TRUE;
    }
}

static void PatchIat(BYTE* base, SIZE_T imageSize)
{
    if (!base || imageSize < sizeof(IMAGE_DOS_HEADER)) return;
    IMAGE_DOS_HEADER* dos = (IMAGE_DOS_HEADER*)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    if (dos->e_lfanew <= 0) return;

    IMAGE_NT_HEADERS* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;

    IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || dir.Size == 0) return;

    IMAGE_IMPORT_DESCRIPTOR* imp = (IMAGE_IMPORT_DESCRIPTOR*)(base + dir.VirtualAddress);
    for (; imp->Name != 0; ++imp)
    {
        IMAGE_THUNK_DATA* orig = (IMAGE_THUNK_DATA*)(base + (imp->OriginalFirstThunk ? imp->OriginalFirstThunk : imp->FirstThunk));
        IMAGE_THUNK_DATA* iat = (IMAGE_THUNK_DATA*)(base + imp->FirstThunk);
        if (!orig || !iat) continue;
        for (; orig->u1.AddressOfData != 0; ++orig, ++iat)
        {
            if (IMAGE_SNAP_BY_ORDINAL(orig->u1.Ordinal)) continue;
            IMAGE_IMPORT_BY_NAME* name = (IMAGE_IMPORT_BY_NAME*)(base + orig->u1.AddressOfData);
            if (strcmp((const char*)name->Name, "QueryPerformanceCounter") != 0) continue;
            if ((void*)iat->u1.Function == (void*)&HookQPC) continue;

            DWORD oldProtect = 0;
            if (VirtualProtect(&iat->u1.Function, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProtect))
            {
                InterlockedExchangePointer((PVOID volatile*)&iat->u1.Function, (PVOID)&HookQPC);
                VirtualProtect(&iat->u1.Function, sizeof(ULONG_PTR), oldProtect, &oldProtect);
                InterlockedIncrement(&g_patched);
            }
        }
    }
}

static bool ShouldPatchPath(const wchar_t* path)
{
    if (!path || !path[0]) return false;
    // Only patch modules under the game folder. Skip system DLLs, UE4SS, Mono,
    // CSharpLoader, and this DLL itself.
    if (!wcsstr(path, L"BlackMythWukong")) return false;
    if (wcsstr(path, L"\\ue4ss\\") || wcsstr(path, L"\\UE4SS\\")) return false;
    if (wcsstr(path, L"\\CSharpLoader\\")) return false;
    if (wcsstr(path, L"\\Mono") || wcsstr(path, L"mono-")) return false;
    if (wcsstr(path, L"BMWSpeed.dll")) return false;
    return true;
}

static void ScanAllModules()
{
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
    if (snap == INVALID_HANDLE_VALUE) return;
    MODULEENTRY32W me;
    ZeroMemory(&me, sizeof(me));
    me.dwSize = sizeof(me);
    if (Module32FirstW(snap, &me))
    {
        do
        {
            if (!ShouldPatchPath(me.szExePath)) continue;
            PatchIat((BYTE*)me.modBaseAddr, me.modBaseSize);
        } while (Module32NextW(snap, &me));
    }
    CloseHandle(snap);
}

extern "C" __declspec(dllexport) int BMWSpeed_Install()
{
    bool firstInstall = (g_ntQPC == nullptr);
    if (!g_ntQPC)
    {
        HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        if (ntdll) g_ntQPC = (NtQPCFn)GetProcAddress(ntdll, "NtQueryPerformanceCounter");
    }
    if (!g_ntQPC) return -1;

    if (firstInstall)
    {
        LARGE_INTEGER real;
        if (g_ntQPC(&real, nullptr) >= 0)
        {
            g_baseReal.store(real.QuadPart, std::memory_order_relaxed);
            g_baseFake.store(real.QuadPart, std::memory_order_relaxed);
        }
    }

    ScanAllModules();
    return (int)InterlockedCompareExchange(&g_patched, 0, 0);
}

extern "C" __declspec(dllexport) void BMWSpeed_SetSpeed(float speed)
{
    if (!(speed > 0.0f)) speed = 1.0f;
    if (speed < 0.0001f) speed = 0.0001f;
    if (speed > 20.0f) speed = 20.0f;

    if (!g_ntQPC)
    {
        g_speedBits.store(FloatToBits(speed), std::memory_order_release);
        return;
    }

    while (InterlockedCompareExchange(&g_writeLock, 1, 0) != 0)
        _mm_pause();

    float old = BitsToFloat(g_speedBits.load(std::memory_order_relaxed));
    if (fabs((double)speed - (double)old) < 0.00001)
    {
        InterlockedExchange(&g_writeLock, 0);
        return;
    }

    // Publish the writer as active so concurrent scaled readers retry.
    g_epoch.fetch_add(1, std::memory_order_seq_cst);

    LARGE_INTEGER real;
    if (g_ntQPC(&real, nullptr) < 0)
    {
        g_speedBits.store(FloatToBits(speed), std::memory_order_release);
        g_epoch.fetch_add(1, std::memory_order_seq_cst);
        InterlockedExchange(&g_writeLock, 0);
        return;
    }

    bool oldFast = IsOneSpeed(old);
    bool newFast = IsOneSpeed(speed);
    LONGLONG off = g_offset.load(std::memory_order_relaxed);
    LONGLONG br = g_baseReal.load(std::memory_order_relaxed);
    LONGLONG bf = g_baseFake.load(std::memory_order_relaxed);
    double current;
    if (oldFast)
        current = (double)real.QuadPart + (double)off;
    else
        current = (double)bf + (double)(real.QuadPart - br) * (double)old;

    if (newFast)
    {
        LONGLONG newOff = (LONGLONG)(current - (double)real.QuadPart);
        g_offset.store(newOff, std::memory_order_relaxed);
    }
    else
    {
        g_baseReal.store(real.QuadPart, std::memory_order_relaxed);
        g_baseFake.store((LONGLONG)current, std::memory_order_relaxed);
    }
    g_speedBits.store(FloatToBits(speed), std::memory_order_release);

    // Publish stable state again.
    g_epoch.fetch_add(1, std::memory_order_seq_cst);
    InterlockedExchange(&g_writeLock, 0);
}

extern "C" __declspec(dllexport) float BMWSpeed_GetSpeed()
{
    return BitsToFloat(g_speedBits.load(std::memory_order_relaxed));
}

extern "C" __declspec(dllexport) int BMWSpeed_PatchedCount()
{
    return (int)InterlockedCompareExchange((volatile LONG*)&g_patched, 0, 0);
}
