#pragma once
#include <charconv>
#include <string>
#include <string_view>

// Locate one allowlisted key without reserializing the file. Offsets refer to
// the original bytes, including BOM, comments, credentials and mixed newlines.
namespace PluginIniOptions
{
    struct ValueToken { size_t start{}, length{}; std::string value; };
    struct BooleanToken
    {
        size_t start{}, length{};
        bool value{}, numeric{};
    };

    namespace detail
    {
        using View = std::string_view;

        inline View Trim(View text)
        {
            const auto first = text.find_first_not_of(" \t\r");
            if (first == View::npos) return {};
            return text.substr(first, text.find_last_not_of(" \t\r") - first + 1);
        }

        inline bool EqualName(View a, View b)
        {
            const auto lower = [](char c) { return c >= 'A' && c <= 'Z' ? c + ('a' - 'A') : c; };
            if (a.size() != b.size()) return false;
            for (size_t i = 0; i < a.size(); ++i)
                if (lower(a[i]) != lower(b[i])) return false;
            return true;
        }

        inline bool CommentOrEmpty(View text)
        {
            return text.empty() || text.front() == ';' || text.front() == '#';
        }

        struct Location
        {
            size_t sectionEnd{View::npos}; // Insert after the first matching header.
            size_t lineStart{View::npos}, lineEnd{}, valueStart{};
            View rawValue;
            bool Found() const { return lineStart != View::npos; }
        };

        enum class Syntax { String, Boolean };

        // Success includes an absent key. Duplicates and unsupported encodings
        // reject the entire edit, even if a valid occurrence was seen first.
        inline bool Locate(View bytes, View section, View key, Location& result, Syntax syntax = Syntax::String)
        {
            if (bytes.find('\0') != View::npos) return false;
            bool active = section.empty();
            size_t cursor = bytes.starts_with("\xef\xbb\xbf") ? 3 : 0;
            while (cursor < bytes.size())
            {
                const auto start = cursor;
                const auto newline = bytes.find('\n', start);
                const auto line = bytes.substr(start, newline - start);
                cursor = newline == View::npos ? bytes.size() : newline + 1;
                const auto trimmed = Trim(line);
                if (CommentOrEmpty(trimmed)) continue;
                if (trimmed.front() == '[')
                {
                    const auto close = trimmed.find(']');
                    // Only booleans require a clean or commented header suffix.
                    const bool valid = close != View::npos &&
                        (syntax == Syntax::String || CommentOrEmpty(Trim(trimmed.substr(close + 1))));
                    active = valid ? EqualName(Trim(trimmed.substr(1, close - 1)), section) : section.empty();
                    if (valid && active && result.sectionEnd == View::npos) result.sectionEnd = cursor;
                    continue;
                }
                if (!active) continue;
                const auto equals = line.find('=');
                if (equals == View::npos || !EqualName(Trim(line.substr(0, equals)), key)) continue;
                if (result.Found()) return false;
                result.lineStart = start;
                result.lineEnd = cursor;
                result.valueStart = start + equals + 1;
                result.rawValue = line.substr(equals + 1);
            }
            return true;
        }
    }

    inline bool FindValue(const std::string& bytes, const std::string& section, const std::string& key, ValueToken& result)
    {
        detail::Location match;
        if (!detail::Locate(bytes, section, key, match) || !match.Found()) return false;
        const auto value = detail::Trim(match.rawValue);
        const auto start = value.empty() ? 0 : match.rawValue.find_first_not_of(" \t");
        result = {match.valueStart + start, value.size(), std::string(value)};
        return true;
    }

    inline bool FindInteger(const std::string& bytes, const std::string& section, const std::string& key, int& result)
    {
        ValueToken token;
        if (!FindValue(bytes, section, key, token) || token.value.empty()) return false;
        const auto* begin = token.value.data();
        const auto* end = begin + token.value.size();
        if (*begin == '+')
        {
            ++begin;
            if (begin == end || *begin == '-') return false;
        }
        int value{};
        const auto parsed = std::from_chars(begin, end, value);
        if (parsed.ec != std::errc{} || parsed.ptr != end) return false;
        result = value;
        return true;
    }

    inline bool SetValue(std::string& bytes, const std::string& section, const std::string& key, const std::string& value)
    {
        ValueToken token;
        if (value.find_first_of("\r\n\0", 0, 3) != std::string::npos || !FindValue(bytes, section, key, token)) return false;
        bytes.replace(token.start, token.length, value);
        return true;
    }

    inline bool DeleteValue(std::string& bytes, const std::string& section, const std::string& key)
    {
        detail::Location match;
        if (!detail::Locate(bytes, section, key, match) || !match.Found()) return false;
        bytes.erase(match.lineStart, match.lineEnd - match.lineStart);
        return true;
    }

    inline bool EnsureValue(std::string& bytes, const std::string& section, const std::string& key, const std::string& value)
    {
        detail::Location match;
        if (!detail::Locate(bytes, section, key, match)) return false;
        if (match.Found()) return true;
        if (value.find_first_of("\r\n\0", 0, 3) != std::string::npos) return false;
        const std::string newline = bytes.find("\r\n") == std::string::npos ? "\n" : "\r\n";
        const auto line = key + "=" + value + newline;
        if (match.sectionEnd != std::string::npos)
        {
            const bool terminated = bytes[match.sectionEnd - 1] == '\n';
            bytes.insert(match.sectionEnd, terminated ? line : newline + line);
        }
        else
        {
            if (!bytes.empty() && bytes.back() != '\n') bytes += newline;
            bytes += "[" + section + "]" + newline + line;
        }
        return true;
    }

    inline bool FindBoolean(const std::string& bytes, const std::string& section,
        const std::string& key, BooleanToken& result)
    {
        detail::Location match;
        if (!detail::Locate(bytes, section, key, match, detail::Syntax::Boolean) || !match.Found()) return false;
        const auto start = match.rawValue.find_first_not_of(" \t");
        if (start == std::string::npos) return false;
        const auto end = match.rawValue.find_first_of(" \t\r;#", start);
        const auto token = match.rawValue.substr(start, end - start);
        if (end != std::string::npos && !detail::CommentOrEmpty(detail::Trim(match.rawValue.substr(end)))) return false;
        if (token != "0" && token != "1" && token != "true" && token != "false") return false;
        result = {match.valueStart + start, token.size(), token == "1" || token == "true", token == "0" || token == "1"};
        return true;
    }

    inline bool SetBoolean(std::string& bytes, const std::string& section, const std::string& key, bool value)
    {
        BooleanToken token;
        if (!FindBoolean(bytes, section, key, token)) return false;
        bytes.replace(token.start, token.length, token.numeric ? (value ? "1" : "0") : (value ? "true" : "false"));
        return true;
    }
}
