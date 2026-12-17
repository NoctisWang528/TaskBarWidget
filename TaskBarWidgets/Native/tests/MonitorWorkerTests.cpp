#include "../TrafficMonitor/MonitorWorker.h"
#include <atomic>
#include <iostream>
#include <thread>
#include <stdexcept>

CWinApp testApplication;

int wmain()
{
    if (!AfxWinInit(GetModuleHandleW(nullptr), nullptr, GetCommandLineW(), SW_HIDE)) return 1;
    CEvent started, release, next;
    std::atomic<int> calls{};
    bool finished = false;
    MonitorWorker worker;
    if (!worker.Start(MonitorWorker::Mode::OnRequest, [&] {
        if (++calls == 1)
        {
            started.SetEvent();
            ::WaitForSingleObject(release.m_hObject, 4000);
        }
        else next.SetEvent();
    })) return 2;
    if (::WaitForSingleObject(started.m_hObject, 50) != WAIT_TIMEOUT) return 3;
    worker.Request();
    if (::WaitForSingleObject(started.m_hObject, 2000) != WAIT_OBJECT_0) return 4;
    for (int i = 0; i < 100; ++i) worker.Request();
    release.SetEvent();
    if (::WaitForSingleObject(next.m_hObject, 2000) != WAIT_OBJECT_0) return 5;
    if (::WaitForSingleObject(next.m_hObject, 50) != WAIT_TIMEOUT || calls != 2) return 6;
    worker.Stop();
    worker.Stop();

    // Stop while an initializer is in flight. No HWND or UI message pump is needed.
    if (!worker.Start(MonitorWorker::Mode::Once, [&] {
        started.SetEvent();
        finished = ::WaitForSingleObject(release.m_hObject, 4000) == WAIT_OBJECT_0;
    })) return 7;
    if (::WaitForSingleObject(started.m_hObject, 2000) != WAIT_OBJECT_0) return 8;
    std::thread unblock([&] { ::Sleep(25); release.SetEvent(); });
    worker.Stop();
    unblock.join();
    if (!finished) return 9;

    if (!worker.Start(MonitorWorker::Mode::OnRequest, [&] {
        if (++calls == 3) throw std::runtime_error("simulated acquisition failure");
        next.SetEvent();
    }, [&] { started.SetEvent(); })) return 12;
    worker.Request();
    if (::WaitForSingleObject(started.m_hObject, 2000) != WAIT_OBJECT_0) return 13;
    worker.Request();
    if (::WaitForSingleObject(next.m_hObject, 2000) != WAIT_OBJECT_0 || calls != 4) return 14;
    worker.Stop();

    // Rapid restart exercises both a callback that returns immediately and a
    // queued tick that may race with cancellation. Nothing may run after Stop.
    for (int i = 0; i < 50; ++i)
    {
        const auto previous = calls.load();
        if (!worker.Start(MonitorWorker::Mode::OnRequest, [&] { ++calls; })) return 10;
        worker.Request();
        worker.Stop();
        if (calls != previous && calls != previous + 1) return 11;
    }
    std::cout << "MFC monitor worker passed: idle, coalescing, in-flight shutdown and 50 rapid restarts.\n";
    return 0;
}
