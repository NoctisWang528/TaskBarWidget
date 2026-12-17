#pragma once
#include <algorithm>
#include <string>
#include <vector>

namespace NetworkSelection
{
    // The counter table supplies the persisted identity. The adapter description
    // is retained only for matching preferences from older settings clients.
    template<class Connections>
    int Preferred(const Connections& connections, const std::string& name)
    {
        if (name.empty()) return 0;
        int legacy = 0;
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
