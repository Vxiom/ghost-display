#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <sddl.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <stdint.h>
#include <stdio.h>
#include <stdarg.h>
#include <string.h>

static constexpr uint32_t GHOST_IDD_MAGIC = 0x47494444u; // 'GIDD'
static constexpr uint32_t GHOST_IDD_VERSION = 1u;
static constexpr uint32_t GHOST_IDD_MAX_SLOTS = 8u;
static constexpr uint32_t GHOST_IDD_NUM_BUFS = 3u;

#pragma pack(push, 8)
struct alignas(8) GhostIddSlotInfo {
    uint32_t Magic;
    uint32_t Version;
    uint32_t OwnerPid;
    uint32_t Generation;
    uint64_t SwapChainKey;
    uint32_t AdapterLuidLow;
    int32_t  AdapterLuidHigh;
    uint32_t Width;
    uint32_t Height;
    uint32_t Format;
    volatile LONG ActiveBuf;
    volatile LONG64 FrameSeq;
    volatile LONG64 LastQpc;
};

struct alignas(8) GhostIddSharedTable {
    uint32_t Magic;
    uint32_t Version;
    volatile LONG64 QpcFrequency;
    volatile LONG64 ConsumerHeartbeatQpc;
    uint32_t SlotCount;
    uint32_t Reserved;
    GhostIddSlotInfo Slots[GHOST_IDD_MAX_SLOTS];
};
#pragma pack(pop)

static_assert(sizeof(GhostIddSlotInfo) == 64, "GhostIddSlotInfo must be 64 bytes");
static_assert(sizeof(GhostIddSharedTable) == 544, "GhostIddSharedTable must be 544 bytes");

struct LocalSlotState {
    bool InUse;
    int GlobalSlotIndex;
    uint64_t SwapChainKey;
    ID3D11Device* Device;
    uint32_t Width;
    uint32_t Height;
    uint32_t Format;
    uint32_t Generation;
    uint32_t AdapterLuidLow;
    int32_t AdapterLuidHigh;
    HANDLE hEvent;
    ID3D11Texture2D* Textures[GHOST_IDD_NUM_BUFS];
    IDXGIKeyedMutex* KeyedMutexes[GHOST_IDD_NUM_BUFS];
    HANDLE SharedHandles[GHOST_IDD_NUM_BUFS];
    LONG AcquireFailLogs;
};

static INIT_ONCE g_initOnce = INIT_ONCE_STATIC_INIT;
static CRITICAL_SECTION g_cs;
static LARGE_INTEGER g_qpcFreq = {};
static DWORD g_pid = 0;
static HANDLE g_hMutex = nullptr;
static HANDLE g_hMap = nullptr;
static GhostIddSharedTable* g_table = nullptr;
static LocalSlotState g_localSlots[GHOST_IDD_MAX_SLOTS] = {};

static void WriteLog(const char* fmt, ...) {
    HANDLE hFile = CreateFileW(
        L"C:\\VirtualDisplayDriver\\ghost_idd_export.log",
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        return;
    }

    SYSTEMTIME st = {};
    GetLocalTime(&st);

    char msg[512];
    va_list args;
    va_start(args, fmt);
    int nMsg = vsnprintf(msg, sizeof(msg), fmt, args);
    va_end(args);
    if (nMsg < 0) nMsg = 0;
    if (nMsg >= (int)sizeof(msg)) nMsg = (int)sizeof(msg) - 1;
    msg[nMsg] = '\0';

    char line[640];
    int nLine = snprintf(
        line,
        sizeof(line),
        "[%04u-%02u-%02u %02u:%02u:%02u.%03u pid=%lu] %s\r\n",
        st.wYear, st.wMonth, st.wDay,
        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
        (unsigned long)g_pid,
        msg);
    if (nLine > 0) {
        DWORD written = 0;
        WriteFile(hFile, line, (DWORD)nLine, &written, nullptr);
    }
    CloseHandle(hFile);
}

static bool BuildSharedSecurityAttributes(SECURITY_ATTRIBUTES* sa, PSECURITY_DESCRIPTOR* outSd) {
    *outSd = nullptr;
    ZeroMemory(sa, sizeof(*sa));
    sa->nLength = sizeof(*sa);
    sa->bInheritHandle = FALSE;
    // Grant full access to Administrators (BA), SYSTEM (SY), Local Service (LS), Authenticated Users (AU)
    BOOL ok = ConvertStringSecurityDescriptorToSecurityDescriptorW(
        L"D:(A;;GA;;;BA)(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;AU)",
        SDDL_REVISION_1,
        outSd,
        nullptr);
    if (!ok || !*outSd) {
        return false;
    }
    sa->lpSecurityDescriptor = *outSd;
    return true;
}

static BOOL CALLBACK InitOnceCallback(PINIT_ONCE, PVOID, PVOID*) {
    InitializeCriticalSection(&g_cs);
    QueryPerformanceFrequency(&g_qpcFreq);
    g_pid = GetCurrentProcessId();
    ZeroMemory(g_localSlots, sizeof(g_localSlots));

    SECURITY_ATTRIBUTES sa = {};
    PSECURITY_DESCRIPTOR pSd = nullptr;
    bool hasSa = BuildSharedSecurityAttributes(&sa, &pSd);
    SECURITY_ATTRIBUTES* pSa = hasSa ? &sa : nullptr;

    g_hMutex = CreateMutexW(pSa, FALSE, L"Global\\GhostDisplay_IddSlots_Mutex");
    DWORD mutexErr = GetLastError();

    g_hMap = CreateFileMappingW(
        INVALID_HANDLE_VALUE,
        pSa,
        PAGE_READWRITE,
        0,
        (DWORD)sizeof(GhostIddSharedTable),
        L"Global\\GhostDisplay_IddSlots_v1");
    DWORD mapErr = GetLastError();

    if (pSd) {
        LocalFree(pSd);
        pSd = nullptr;
    }

    if (g_hMap) {
        g_table = (GhostIddSharedTable*)MapViewOfFile(
            g_hMap,
            FILE_MAP_ALL_ACCESS,
            0,
            0,
            sizeof(GhostIddSharedTable));
        if (g_table) {
            if (g_hMutex) {
                WaitForSingleObject(g_hMutex, 500);
            }
            if (g_table->Magic != GHOST_IDD_MAGIC || g_table->Version != GHOST_IDD_VERSION) {
                ZeroMemory((void*)g_table, sizeof(GhostIddSharedTable));
                g_table->Version = GHOST_IDD_VERSION;
                g_table->QpcFrequency = g_qpcFreq.QuadPart;
                g_table->SlotCount = GHOST_IDD_MAX_SLOTS;
                MemoryBarrier();
                g_table->Magic = GHOST_IDD_MAGIC;
            } else {
                g_table->QpcFrequency = g_qpcFreq.QuadPart;
                g_table->SlotCount = GHOST_IDD_MAX_SLOTS;
            }
            if (g_hMutex) {
                ReleaseMutex(g_hMutex);
            }
            WriteLog("Init OK qpcFreq=%lld mutexErr=%lu mapErr=%lu hasSa=%d",
                (long long)g_qpcFreq.QuadPart,
                (unsigned long)mutexErr,
                (unsigned long)mapErr,
                hasSa ? 1 : 0);
        } else {
            WriteLog("MapViewOfFile failed err=%lu", (unsigned long)GetLastError());
        }
    } else {
        WriteLog("CreateFileMappingW failed err=%lu hasSa=%d", (unsigned long)mapErr, hasSa ? 1 : 0);
    }

    return TRUE;
}

static void EnsureInitialized() {
    InitOnceExecuteOnce(&g_initOnce, InitOnceCallback, nullptr, nullptr);
}

static bool IsPidAlive(uint32_t pid) {
    if (pid == 0) return false;
    if (pid == g_pid) return true;
    HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!hProc) {
        DWORD err = GetLastError();
        // If access is denied, the process still exists.
        return err == ERROR_ACCESS_DENIED;
    }
    DWORD exitCode = 0;
    bool alive = GetExitCodeProcess(hProc, &exitCode) && exitCode == STILL_ACTIVE;
    CloseHandle(hProc);
    return alive;
}

static void ReleaseLocalSlotResources(LocalSlotState* ls) {
    for (uint32_t b = 0; b < GHOST_IDD_NUM_BUFS; b++) {
        if (ls->KeyedMutexes[b]) {
            ls->KeyedMutexes[b]->Release();
            ls->KeyedMutexes[b] = nullptr;
        }
        if (ls->Textures[b]) {
            ls->Textures[b]->Release();
            ls->Textures[b] = nullptr;
        }
        if (ls->SharedHandles[b]) {
            CloseHandle(ls->SharedHandles[b]);
            ls->SharedHandles[b] = nullptr;
        }
    }
}

static int FindOrClaimGlobalSlot(uint64_t swapChainKey, LONG64 nowQpc) {
    if (!g_table) return -1;

    if (g_hMutex) {
        WaitForSingleObject(g_hMutex, 200);
    }

    int chosen = -1;
    // First look for an existing slot belonging to this PID and SwapChainKey
    for (uint32_t i = 0; i < GHOST_IDD_MAX_SLOTS; i++) {
        GhostIddSlotInfo* s = &g_table->Slots[i];
        if (s->Magic == GHOST_IDD_MAGIC && s->OwnerPid == g_pid && s->SwapChainKey == swapChainKey) {
            chosen = (int)i;
            break;
        }
    }

    // Otherwise claim an unused or stale slot
    if (chosen < 0) {
        for (uint32_t i = 0; i < GHOST_IDD_MAX_SLOTS; i++) {
            GhostIddSlotInfo* s = &g_table->Slots[i];
            bool freeSlot = (s->Magic != GHOST_IDD_MAGIC);
            bool deadOwner = (!freeSlot && s->OwnerPid != g_pid && !IsPidAlive(s->OwnerPid));
            bool staleSlot = (!freeSlot && s->LastQpc > 0 && g_qpcFreq.QuadPart > 0 &&
                              (nowQpc - s->LastQpc) > (2LL * g_qpcFreq.QuadPart));
            if (freeSlot || deadOwner || staleSlot) {
                uint32_t prevGen = (s->Magic == GHOST_IDD_MAGIC) ? s->Generation : 0u;
                ZeroMemory((void*)s, sizeof(GhostIddSlotInfo));
                s->Version = GHOST_IDD_VERSION;
                s->OwnerPid = g_pid;
                s->Generation = prevGen;
                s->SwapChainKey = swapChainKey;
                s->ActiveBuf = 0;
                s->FrameSeq = 0;
                s->LastQpc = nowQpc;
                MemoryBarrier();
                s->Magic = GHOST_IDD_MAGIC;
                chosen = (int)i;
                WriteLog("Claimed slot=%d swapChain=0x%llX reason=%s",
                    chosen,
                    (unsigned long long)swapChainKey,
                    freeSlot ? "free" : (deadOwner ? "deadOwner" : "stale"));
                break;
            }
        }
    }

    if (g_hMutex) {
        ReleaseMutex(g_hMutex);
    }
    return chosen;
}

static LocalSlotState* GetOrCreateLocalSlot(uint64_t swapChainKey, LONG64 nowQpc) {
    for (uint32_t i = 0; i < GHOST_IDD_MAX_SLOTS; i++) {
        if (g_localSlots[i].InUse && g_localSlots[i].SwapChainKey == swapChainKey) {
            return &g_localSlots[i];
        }
    }

    int globalIdx = FindOrClaimGlobalSlot(swapChainKey, nowQpc);
    if (globalIdx < 0 || globalIdx >= (int)GHOST_IDD_MAX_SLOTS) {
        WriteLog("No free global slot for swapChain=0x%llX", (unsigned long long)swapChainKey);
        return nullptr;
    }

    LocalSlotState* ls = &g_localSlots[globalIdx];
    if (ls->InUse) {
        ReleaseLocalSlotResources(ls);
        if (ls->hEvent) {
            CloseHandle(ls->hEvent);
            ls->hEvent = nullptr;
        }
    }
    ZeroMemory(ls, sizeof(*ls));
    ls->InUse = true;
    ls->GlobalSlotIndex = globalIdx;
    ls->SwapChainKey = swapChainKey;
    return ls;
}

static bool QueryDeviceAdapterLuid(ID3D11Device* dev, uint32_t* outLow, int32_t* outHigh) {
    *outLow = 0;
    *outHigh = 0;
    IDXGIDevice* dxgiDev = nullptr;
    HRESULT hr = dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    if (FAILED(hr) || !dxgiDev) return false;

    IDXGIAdapter* adapter = nullptr;
    hr = dxgiDev->GetAdapter(&adapter);
    dxgiDev->Release();
    if (FAILED(hr) || !adapter) return false;

    DXGI_ADAPTER_DESC desc = {};
    hr = adapter->GetDesc(&desc);
    adapter->Release();
    if (FAILED(hr)) return false;

    *outLow = (uint32_t)desc.AdapterLuid.LowPart;
    *outHigh = (int32_t)desc.AdapterLuid.HighPart;
    return true;
}

static bool EnsureSlotTextures(LocalSlotState* ls, GhostIddSlotInfo* slot, ID3D11Device* dev, const D3D11_TEXTURE2D_DESC& srcDesc) {
    bool hasAll = (ls->Textures[0] != nullptr && ls->Textures[1] != nullptr && ls->Textures[2] != nullptr);
    if (hasAll &&
        ls->Device == dev &&
        ls->Width == srcDesc.Width &&
        ls->Height == srcDesc.Height &&
        ls->Format == (uint32_t)srcDesc.Format) {
        return true;
    }

    ReleaseLocalSlotResources(ls);

    SECURITY_ATTRIBUTES sa = {};
    PSECURITY_DESCRIPTOR pSd = nullptr;
    bool hasSa = BuildSharedSecurityAttributes(&sa, &pSd);
    SECURITY_ATTRIBUTES* pSa = hasSa ? &sa : nullptr;

    if (!ls->hEvent) {
        wchar_t evtName[128];
        _snwprintf_s(evtName, _countof(evtName), _TRUNCATE, L"Global\\GhostDisplay_IddEvt_%u", (unsigned)ls->GlobalSlotIndex);
        ls->hEvent = CreateEventW(pSa, FALSE, FALSE, evtName);
        if (!ls->hEvent) {
            WriteLog("CreateEventW failed slot=%d err=%lu", ls->GlobalSlotIndex, (unsigned long)GetLastError());
        }
    }

    uint32_t luidLow = 0;
    int32_t luidHigh = 0;
    QueryDeviceAdapterLuid(dev, &luidLow, &luidHigh);

    LONG nextGen = InterlockedIncrement((volatile LONG*)&slot->Generation);
    if (nextGen <= 0) {
        nextGen = InterlockedIncrement((volatile LONG*)&slot->Generation);
    }

    D3D11_TEXTURE2D_DESC td = {};
    td.Width = srcDesc.Width;
    td.Height = srcDesc.Height;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = srcDesc.Format;
    td.SampleDesc.Count = 1;
    td.SampleDesc.Quality = 0;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    td.CPUAccessFlags = 0;
    td.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

    bool allOk = true;
    for (uint32_t b = 0; b < GHOST_IDD_NUM_BUFS; b++) {
        ID3D11Texture2D* tex = nullptr;
        HRESULT hr = dev->CreateTexture2D(&td, nullptr, &tex);
        if (FAILED(hr) || !tex) {
            WriteLog("CreateTexture2D failed slot=%d buf=%u %ux%u fmt=%u hr=0x%08lX",
                ls->GlobalSlotIndex, (unsigned)b, (unsigned)td.Width, (unsigned)td.Height, (unsigned)td.Format, (unsigned long)hr);
            allOk = false;
            break;
        }
        ls->Textures[b] = tex;

        IDXGIKeyedMutex* km = nullptr;
        hr = tex->QueryInterface(__uuidof(IDXGIKeyedMutex), (void**)&km);
        if (FAILED(hr) || !km) {
            WriteLog("QI IDXGIKeyedMutex failed slot=%d buf=%u hr=0x%08lX",
                ls->GlobalSlotIndex, (unsigned)b, (unsigned long)hr);
            allOk = false;
            break;
        }
        ls->KeyedMutexes[b] = km;

        IDXGIResource1* res1 = nullptr;
        hr = tex->QueryInterface(__uuidof(IDXGIResource1), (void**)&res1);
        if (FAILED(hr) || !res1) {
            WriteLog("QI IDXGIResource1 failed slot=%d buf=%u hr=0x%08lX",
                ls->GlobalSlotIndex, (unsigned)b, (unsigned long)hr);
            allOk = false;
            break;
        }

        wchar_t texName[160];
        _snwprintf_s(texName, _countof(texName), _TRUNCATE,
            L"Global\\GhostDisplay_IddTex_%u_%u_%u",
            (unsigned)ls->GlobalSlotIndex,
            (unsigned)nextGen,
            (unsigned)b);
        HANDLE hShared = nullptr;
        hr = res1->CreateSharedHandle(
            pSa,
            DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE,
            texName,
            &hShared);
        res1->Release();
        if (FAILED(hr) || !hShared) {
            WriteLog("CreateSharedHandle failed slot=%d buf=%u gen=%ld hr=0x%08lX",
                ls->GlobalSlotIndex, (unsigned)b, (long)nextGen, (unsigned long)hr);
            allOk = false;
            break;
        }
        ls->SharedHandles[b] = hShared;
    }

    if (pSd) {
        LocalFree(pSd);
        pSd = nullptr;
    }

    if (!allOk) {
        ReleaseLocalSlotResources(ls);
        return false;
    }

    ls->Device = dev;
    ls->Width = srcDesc.Width;
    ls->Height = srcDesc.Height;
    ls->Format = (uint32_t)srcDesc.Format;
    ls->Generation = (uint32_t)nextGen;
    ls->AdapterLuidLow = luidLow;
    ls->AdapterLuidHigh = luidHigh;

    slot->AdapterLuidLow = luidLow;
    slot->AdapterLuidHigh = luidHigh;
    slot->Width = srcDesc.Width;
    slot->Height = srcDesc.Height;
    slot->Format = (uint32_t)srcDesc.Format;
    MemoryBarrier();

    WriteLog("slot=%d gen=%u %ux%u fmt=%u luid=(%u,%d) created OK",
        ls->GlobalSlotIndex,
        (unsigned)ls->Generation,
        (unsigned)ls->Width,
        (unsigned)ls->Height,
        (unsigned)ls->Format,
        (unsigned)ls->AdapterLuidLow,
        (int)ls->AdapterLuidHigh);
    return true;
}

extern "C" void __stdcall GhostIdd_OnFrame(void* hSwapChain, ID3D11Device* dev, IDXGISurface* surface) {
    if (!dev || !surface) {
        return;
    }

    EnsureInitialized();
    if (!g_table) {
        return;
    }

    LARGE_INTEGER nowLi = {};
    QueryPerformanceCounter(&nowLi);
    LONG64 nowQpc = nowLi.QuadPart;
    uint64_t scKey = (uint64_t)(uintptr_t)hSwapChain;

    EnterCriticalSection(&g_cs);

    LocalSlotState* ls = GetOrCreateLocalSlot(scKey, nowQpc);
    if (!ls || ls->GlobalSlotIndex < 0 || ls->GlobalSlotIndex >= (int)GHOST_IDD_MAX_SLOTS) {
        LeaveCriticalSection(&g_cs);
        return;
    }

    GhostIddSlotInfo* slot = &g_table->Slots[ls->GlobalSlotIndex];
    LONG64 hb = InterlockedCompareExchange64(&g_table->ConsumerHeartbeatQpc, 0, 0);
    LONG64 curSeq = InterlockedCompareExchange64(&slot->FrameSeq, 0, 0);
    bool consumerActive = (hb > 0 && g_qpcFreq.QuadPart > 0 && (nowQpc - hb) <= (3LL * g_qpcFreq.QuadPart));

    if (curSeq >= 1 && !consumerActive) {
        InterlockedExchange64(&slot->LastQpc, nowQpc);
        LeaveCriticalSection(&g_cs);
        return;
    }

    ID3D11Texture2D* srcTex = nullptr;
    HRESULT hr = surface->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&srcTex);
    if (FAILED(hr) || !srcTex) {
        LeaveCriticalSection(&g_cs);
        return;
    }

    D3D11_TEXTURE2D_DESC srcDesc = {};
    srcTex->GetDesc(&srcDesc);

    if (!EnsureSlotTextures(ls, slot, dev, srcDesc)) {
        srcTex->Release();
        LeaveCriticalSection(&g_cs);
        return;
    }

    ID3D11DeviceContext* ctx = nullptr;
    dev->GetImmediateContext(&ctx);
    if (!ctx) {
        srcTex->Release();
        LeaveCriticalSection(&g_cs);
        return;
    }

    int prevActive = (int)InterlockedCompareExchange(&slot->ActiveBuf, 0, 0);
    if (prevActive < 0 || prevActive >= (int)GHOST_IDD_NUM_BUFS) prevActive = 0;
    int start = (prevActive + 1) % (int)GHOST_IDD_NUM_BUFS;

    bool copied = false;
    for (uint32_t k = 0; k < GHOST_IDD_NUM_BUFS; k++) {
        int idx = (start + (int)k) % (int)GHOST_IDD_NUM_BUFS;
        IDXGIKeyedMutex* km = ls->KeyedMutexes[idx];
        ID3D11Texture2D* dstTex = ls->Textures[idx];
        if (!km || !dstTex) continue;

        HRESULT hrAcq = km->AcquireSync(0, 0);
        if (hrAcq == S_OK || hrAcq == WAIT_ABANDONED) {
            ctx->CopyResource(dstTex, srcTex);
            km->ReleaseSync(0);
            InterlockedExchange(&slot->ActiveBuf, (LONG)idx);
            InterlockedExchange64(&slot->LastQpc, nowQpc);
            InterlockedIncrement64(&slot->FrameSeq);
            if (ls->hEvent) {
                SetEvent(ls->hEvent);
            }
            copied = true;
            break;
        }
    }

    if (!copied && ls->AcquireFailLogs < 5) {
        ls->AcquireFailLogs++;
        WriteLog("All 3 keyed mutexes busy on slot=%d (log #%ld)", ls->GlobalSlotIndex, (long)ls->AcquireFailLogs);
    }

    ctx->Release();
    srcTex->Release();
    LeaveCriticalSection(&g_cs);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID) {
    if (ul_reason_for_call == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hModule);
    } else if (ul_reason_for_call == DLL_PROCESS_DETACH) {
        if (g_table) {
            for (uint32_t i = 0; i < GHOST_IDD_MAX_SLOTS; i++) {
                if (g_localSlots[i].InUse &&
                    g_localSlots[i].GlobalSlotIndex >= 0 &&
                    g_localSlots[i].GlobalSlotIndex < (int)GHOST_IDD_MAX_SLOTS) {
                    GhostIddSlotInfo* s = &g_table->Slots[g_localSlots[i].GlobalSlotIndex];
                    if (s->OwnerPid == g_pid && s->SwapChainKey == g_localSlots[i].SwapChainKey) {
                        s->Magic = 0;
                    }
                }
            }
            UnmapViewOfFile((void*)g_table);
            g_table = nullptr;
        }
        if (g_hMap) {
            CloseHandle(g_hMap);
            g_hMap = nullptr;
        }
        if (g_hMutex) {
            CloseHandle(g_hMutex);
            g_hMutex = nullptr;
        }
    }
    return TRUE;
}
