#pragma once

#include "TaskbarRingSources.h"

namespace TaskbarStatusRing
{
    // An online tunnel describes the route Windows prefers, not necessarily
    // the physical link to display. Only connected, physical default routes
    // can supply the underlying medium. Unknown connectivity stays distinct.
    struct NetworkPath
    {
        Frame::Network medium{Frame::Unknown};
        std::uint64_t cost{UINT64_MAX};
        std::uint32_t index{};

        static Frame::Network Medium(std::uint32_t iana) noexcept;
        void Consider(std::uint32_t iana, std::uint32_t interfaceIndex, bool physical, bool connected,
            std::uint32_t routeMetric, std::uint32_t interfaceMetric) noexcept;
    };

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

    // Owned by the monitor worker. Keep only scalar cache keys and readings,
    // never a connection profile or other apartment-bound object.
    class SignalReader
    {
    public:
        const Signals& Read(const Demand& demand, std::uint64_t now) noexcept;
    private:
        void ReadNetwork(std::uint64_t now);
        Demand previous;
        Signals sample;
        std::uint64_t nextSample{}, nextSharingCheck{};
        std::uint32_t sharingIndex{};
        bool sharing{};
    };
}
