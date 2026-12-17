#include "pch.h"
#include "ValueUnitStringFormatter.h"

int ValueUnitStringFormatter::CFPRT_FormatRealValue(wchar_t* output, int length,
    double value, const wchar_t* unit, const wchar_t* zero, bool sign,
    int adaptiveDecimals, int fixedDecimals, int spaces) const
{
    const auto result = FormatRealValue(value, unit, zero, sign, adaptiveDecimals, fixedDecimals, spaces);
    return wcsncpy_s(output, length, result.c_str(), _TRUNCATE);
}
