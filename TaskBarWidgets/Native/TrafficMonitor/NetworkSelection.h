#pragma once
#include <algorithm>
#include <cstdint>
#include <memory>
#include <string>
#include <vector>

namespace NetworkSelection
{
    struct Source
    {
        size_t slot{};
        uint32_t interfaceIndex{};
        std::string description;
    };

    struct Plan
    {
        size_t interfaceCount{};
        bool automatic{};
        std::vector<Source> sources;
    };

    enum class Action { None, Reload, Reselect };

    template<class Connections>
    std::shared_ptr<const Plan> Select(const Connections& connections, size_t count,
        size_t selected, bool all, bool automatic)
    {
        auto plan = std::make_shared<Plan>();
        plan->interfaceCount = count;
        plan->automatic = automatic;
        for (size_t i = 0; i < connections.size(); ++i)
        {
            const auto& item = connections[i];
            if ((!all && i != selected) || item.index < 0 || item.description_2.empty()) continue;
            const auto duplicate = std::any_of(plan->sources.begin(), plan->sources.end(), [&](const auto& source) {
                return source.interfaceIndex == item.interfaceIndex && source.description == item.description_2;
            });
            if (!duplicate) plan->sources.push_back({ static_cast<size_t>(item.index), item.interfaceIndex, item.description_2 });
        }
        return plan;
    }

    // The counter table supplies the persisted identity. The adapter description
    // is retained only for matching preferences from older settings clients.
    template<class Connections>
    int Preferred(const Connections& connections, const std::string& name, int missing = 0)
    {
        if (name.empty()) return missing;
        int legacy = missing;
        for (int i = 0; i < static_cast<int>(connections.size()); ++i)
        {
            if (connections[i].description_2 == name) return i;
            if (connections[i].description == name) legacy = i;
        }
        return legacy;
    }

    template<class Connections>
    std::vector<std::string> Names(const Connections& connections)
    {
        std::vector<std::string> result;
        for (const auto& connection : connections)
        {
            const auto& name = connection.description_2;
            if (!name.empty() && std::find(result.begin(), result.end(), name) == result.end())
                result.push_back(name);
        }
        return result;
    }
}
