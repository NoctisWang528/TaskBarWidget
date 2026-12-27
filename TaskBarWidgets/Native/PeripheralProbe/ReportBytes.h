#pragma once
#include "Protocol.h"
#include <algorithm>
#include <initializer_list>
#include <numeric>
#include <stdexcept>

namespace peripheral
{
inline bool Prefix(const Bytes& report, std::initializer_list<unsigned char> prefix)
{
    return report.size() >= prefix.size() && std::equal(prefix.begin(), prefix.end(), report.begin());
}

// Descriptors set the actual size. Families with a lower limit supply it
// explicitly. Never construct a truncated query.
template<std::size_t Maximum = UINT16_MAX>
Bytes Packet(std::size_t size, std::initializer_list<unsigned char> prefix)
{
    if (size < prefix.size() || size > Maximum) return {};
    Bytes result(size);
    std::copy(prefix.begin(), prefix.end(), result.begin());
    return result;
}

inline unsigned U16(const Bytes& report, std::size_t offset)
{
    if (offset >= report.size() || report.size() - offset < 2) throw std::out_of_range("short HID word");
    return report[offset] | (unsigned(report[offset + 1]) << 8);
}

inline void PutU16(Bytes& report, std::size_t offset, unsigned word)
{
    if (word > UINT16_MAX || offset >= report.size() || report.size() - offset < 2)
        throw std::out_of_range("invalid HID word");
    report[offset] = static_cast<unsigned char>(word & 0xff);
    report[offset + 1] = static_cast<unsigned char>(word >> 8);
}

// Intervals are half-open. Some protocols keep the high byte of a sum.
inline unsigned ByteSum(const Bytes& report, std::size_t first, std::size_t last)
{
    if (first > last || last > report.size()) throw std::out_of_range("invalid HID sum range");
    return std::accumulate(report.begin() + first, report.begin() + last, 0u);
}

inline unsigned char Sum8(const Bytes& report, std::size_t first, std::size_t last)
{
    return static_cast<unsigned char>(ByteSum(report, first, last) & 0xff);
}

inline unsigned Xor(const Bytes& report, std::size_t first, std::size_t last)
{
    if (first > last || last > report.size()) throw std::out_of_range("invalid HID XOR range");
    unsigned value = 0;
    for (auto i = first; i < last; ++i) value ^= report[i];
    return value;
}
}
