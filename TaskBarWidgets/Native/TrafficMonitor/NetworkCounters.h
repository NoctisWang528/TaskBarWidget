#pragma once

#include "NetworkSelection.h"
#include <Windows.h>
#include <iphlpapi.h>
#include <cstddef>
#include <span>

// Each reader owns its storage. A failed/partial query exposes no rows.
class NetworkTable
{
public:
    template<class Query>
    bool Read(Query query)
    {
        count = 0;
        if (buffer.empty()) buffer.resize(sizeof(MIB_IFTABLE));
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            ULONG bytes = static_cast<ULONG>(buffer.size());
            auto* table = reinterpret_cast<MIB_IFTABLE*>(buffer.data());
            const auto result = query(table, &bytes, FALSE);
            if (result == ERROR_INSUFFICIENT_BUFFER)
            {
                if (bytes <= buffer.size()) return false;
                buffer.resize(bytes);
                continue;
            }
            constexpr size_t header = offsetof(MIB_IFTABLE, table);
            if (result != NO_ERROR || bytes < header || bytes > buffer.size() ||
                table->dwNumEntries > (bytes - header) / sizeof(MIB_IFROW)) return false;
            count = table->dwNumEntries;
            for (size_t i = 0; i < count; ++i)
            {
                auto& row = table->table[i];
                row.wszName[std::size(row.wszName) - 1] = 0;
                row.bDescr[(std::min)(static_cast<size_t>(row.dwDescrLen), sizeof(row.bDescr) - 1)] = 0;
                row.dwPhysAddrLen = (std::min)(row.dwPhysAddrLen, static_cast<DWORD>(sizeof(row.bPhysAddr)));
            }
            return true;
        }
        return false;
    }

    std::span<const MIB_IFROW> Rows() const
    {
        if (!count) return {};
        return { reinterpret_cast<const MIB_IFTABLE*>(buffer.data())->table, count };
    }

    // IP_ADAPTER_INFO::Index and MIB_IFROW::dwIndex identify the current
    // adapter. Never persist either one or guess from similar product names.
    int Slot(uint32_t index, const std::string& description) const
    {
        const auto rows = Rows();
        for (size_t i = 0; i < rows.size(); ++i)
        {
            if (index ? rows[i].dwIndex == index : !description.empty() &&
                description == reinterpret_cast<const char*>(rows[i].bDescr))
                return static_cast<int>(i);
        }
        return -1;
    }

    const MIB_IFROW* Find(size_t slot, uint32_t index, const std::string& name) const
    {
        const auto rows = Rows();
        const auto matches = [&](const MIB_IFROW& row) {
            return row.dwIndex == index && name == reinterpret_cast<const char*>(row.bDescr);
        };
        if (slot < rows.size() && matches(rows[slot])) return &rows[slot];
        // GetIfTable may return the same adapters in a different order.
        for (const auto& row : rows)
            if (matches(row)) return &row;
        return nullptr;
    }

private:
    std::vector<unsigned char> buffer;
    size_t count{};
};

class NetworkCounters
{
public:
    struct Sample
    {
        uint64_t uploaded{}, downloaded{};
        uint64_t elapsedMs{ 1 };
        NetworkSelection::Action action{};
    };

    Sample Measure(const NetworkTable& table, const std::shared_ptr<const NetworkSelection::Plan>& plan,
        uint64_t nowMs, unsigned int idleTicks)
    {
        Sample result;
        if (!plan) return result;
        if (table.Rows().size() != plan->interfaceCount) result.action = NetworkSelection::Action::Reload;
        uint64_t down{}, up{};
        for (const auto& source : plan->sources)
        {
            const auto* row = table.Find(source.slot, source.interfaceIndex, source.description);
            if (!row)
            {
                result.action = NetworkSelection::Action::Reload;
                previous.reset();
                return result;
            }
            down += row->dwInOctets;
            up += row->dwOutOctets;
        }

        if (previous != plan)
            idle = 0;
        else if ((lastUp || lastDown) && up >= lastUp && down >= lastDown && nowMs > timestamp)
        {
            result.uploaded = up - lastUp;
            result.downloaded = down - lastDown;
            result.elapsedMs = nowMs - timestamp;
        }
        previous = plan;
        lastDown = down;
        lastUp = up;
        timestamp = nowMs;
        if ((!plan->automatic && !plan->sources.empty()) || result.uploaded || result.downloaded)
            idle = 0;
        else if (++idle >= idleTicks && result.action == NetworkSelection::Action::None)
        {
            // The IP adapter catalog can appear after the counter table at sign-in.
            result.action = plan->sources.empty() ? NetworkSelection::Action::Reload : NetworkSelection::Action::Reselect;
            idle = 0;
        }
        return result;
    }

private:
    std::shared_ptr<const NetworkSelection::Plan> previous;
    uint64_t lastDown{}, lastUp{}, timestamp{};
    unsigned int idle{};
};
