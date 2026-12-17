#pragma once

#include "TaskbarRingDesign.h"

namespace TaskbarStatusRing
{
    // Optional data source for the status ring. Values follow Frame's
    // conventions: -1 means unknown/unavailable, volume and wifi are 0..100,
    // and network defaults to Frame::Unknown.
    struct Signals
    {
        int wifi{ -1 };
        int volume{ -1 };
        bool muted{};
        bool bluetoothAudio{};
        bool highPower{};
        Frame::Network network{ Frame::Unknown };
        std::wstring audioName, input;
        bool latinInput{};
    };

    // Aggregates the requested subsystems in a single call. Subsystems that are
    // not requested stay at their defaults and cost nothing at runtime.
    Signals ReadSignals(bool network, bool audio, bool power, bool input = false) noexcept;
}
