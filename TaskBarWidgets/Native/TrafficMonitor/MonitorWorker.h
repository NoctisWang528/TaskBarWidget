#pragma once

#include <afxwin.h>
#include <afxmt.h>
#include <functional>
#include <memory>

// MFC state stays alive for the callback. Only the owner starts and joins a
// worker. Callbacks never send blocking messages back to that owner.
class MonitorWorker final
{
public:
    enum class Mode { Once, OnRequest };

    ~MonitorWorker() { Stop(); }

    bool Start(Mode mode, std::function<void()> action, std::function<void()> onFailure = {})
    {
        Stop();
        stopping.ResetEvent();
        request.ResetEvent();
        work = [action = std::move(action), onFailure = std::move(onFailure)] {
            try
            {
                action();
                return;
            }
            catch (CException* error) { if (error) error->Delete(); }
            catch (...) { /* Surface failure without leaking driver or configuration data. */ }
            if (onFailure) onFailure();
            else OutputDebugStringW(L"TaskBarWidgets: monitor callback failed.\n");
        };
        runOnce = mode == Mode::Once;
        // Create unstarted so even a very fast callback cannot auto-delete
        // the wrapper before we have taken ownership of the thread handle.
        auto worker = std::make_unique<CWinThread>(&Run, this);
        worker->m_bAutoDelete = FALSE;
        if (!worker->CreateThread())
        {
            work = {};
            return false;
        }
        thread = std::move(worker);
        return true;
    }

    void Request() { request.SetEvent(); }

    void Stop()
    {
        if (!thread) return;
        stopping.SetEvent();
        ::WaitForSingleObject(thread->m_hThread, INFINITE);
        thread.reset();
        work = {};
    }

private:
    static UINT AFX_CDECL Run(LPVOID context)
    {
        auto& worker = *static_cast<MonitorWorker*>(context);
        HANDLE signals[]{ worker.stopping.m_hObject, worker.request.m_hObject };
        if (worker.runOnce)
        {
            if (::WaitForSingleObject(signals[0], 0) == WAIT_TIMEOUT) worker.work();
            return 0;
        }
        // An auto-reset event coalesces ticks while a sample is running. Stop
        // wins if both handles are signaled at the end of a slow sample.
        while (::WaitForMultipleObjects(2, signals, FALSE, INFINITE) == WAIT_OBJECT_0 + 1)
            worker.work();
        return 0;
    }

    CEvent stopping{ FALSE, TRUE };
    CEvent request{ FALSE, FALSE };
    bool runOnce{};
    std::function<void()> work;
    std::unique_ptr<CWinThread> thread;
};
