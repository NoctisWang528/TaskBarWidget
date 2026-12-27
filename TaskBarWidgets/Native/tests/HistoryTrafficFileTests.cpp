// Exercise the production loader/normalizer/writer without creating an application or UI.
#include "../TrafficMonitor/HistoryTrafficFile.cpp"
#include "../TrafficMonitor/TrafficHistorySnapshot.h"
#include <cassert>
#include <filesystem>
#include <iterator>
#include <tuple>
#include <cstdlib>

bool CCommon::FileExist(LPCTSTR path) { return GetFileAttributes(path) != INVALID_FILE_ATTRIBUTES; }
bool Date::DateGreater(const Date& a, const Date& b) { return std::tie(a.year, a.month, a.day) > std::tie(b.year, b.month, b.day); }
bool Date::DateEqual(const Date& a, const Date& b) { return std::tie(a.year, a.month, a.day) == std::tie(b.year, b.month, b.day); }
unsigned __int64 HistoryTraffic::kBytes() const { return up_kBytes + down_kBytes; }

int main(int argc, char** argv)
{
    _set_error_mode(_OUT_TO_STDERR);
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
    assert(argc == 2);
    const auto path = std::filesystem::path{ argv[1] } / "history-roundtrip.dat";
    SYSTEMTIME local{};
    GetLocalTime(&local);
    const std::chrono::sys_days today{std::chrono::year{local.wYear}/local.wMonth/local.wDay};
    const auto previous = std::chrono::year_month_day{today - std::chrono::days{1}};
    const auto monday = TrafficHistorySnapshot::MondayOf(today);
    const auto oldest = monday - std::chrono::weeks{109} + std::chrono::days{2};
    const auto afterWindow = monday - std::chrono::weeks{43};
    auto write = [](std::ofstream& file, std::chrono::year_month_day date, const char* value)
    {
        char line[96]{};
        sprintf_s(line, "%04d/%02u/%02u %s\n", static_cast<int>(date.year()), static_cast<unsigned>(date.month()), static_cast<unsigned>(date.day()), value);
        file << line;
    };
    {
        std::ofstream file{path};
        file << "lines: \"6\"\n";
        write(file, std::chrono::year_month_day{today}, "0/0");
        write(file, previous, "123");
        write(file, previous, "10/20");
        write(file, std::chrono::year_month_day{oldest}, "456");
        write(file, std::chrono::year_month_day{afterWindow - std::chrono::days{1}}, "11/22");
        write(file, std::chrono::year_month_day{afterWindow}, "2/3");
    }
    CHistoryTrafficFile history{path.wstring()};
    history.Load();
    assert(history.Size() == 5 && history.GetTodayTraffic().kBytes() == 0);
    assert(history.GetHistoryTraffics().front().kBytes() == 153);
    assert(!history.GetHistoryTraffics().front().mixed);
    // Check provenance before Save rewrites normalized duplicates as split rows.
    auto loaded = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
    const auto recent = TrafficHistorySnapshot::Select(loaded, today, TrafficHistorySnapshot::ParseWindow(2, 0));
    assert(recent.days.size() == 2 && recent.days[0].totalKiB == 153 && !recent.UploadKiB(recent.days[0]));
    assert(recent.days[1].totalKiB == 0 && recent.UploadKiB(recent.days[1]) == 0);
    assert(history.Save());
    history.Load();
    const auto snapshot = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
    const auto legacy = TrafficHistorySnapshot::Select(snapshot, today);
    assert(!legacy.window && legacy.days.size() == 2 && legacy.days.front().totalKiB == 153 && legacy.days.back().totalKiB == 0);
    const auto page = TrafficHistorySnapshot::Select(snapshot, today, TrafficHistorySnapshot::ParseWindow(66, 1000));
    assert(page.oldestDate == oldest && page.window->weeks == 66 && page.window->weeksBack == 44);
    assert(page.days.size() == 2 && page.days.front().totalKiB == 456 && page.days.back().totalKiB == 33);
    assert(!page.UploadKiB(page.days.front()) && page.UploadKiB(page.days.back()) == 11);

    // A legacy total (even zero) stays distinct from a measured zero after repeated saves.
    for (const auto total : { 0u, 123u })
    {
        const auto amount = std::to_string(total);
        for (bool duplicate : { false, true })
        {
            {
                std::ofstream file{path};
                file << "lines: \"" << (duplicate ? 2 : 1) << "\"\n";
                if (duplicate) write(file, std::chrono::year_month_day{today}, "0/0");
                write(file, std::chrono::year_month_day{today}, amount.c_str());
            }
            history.Load();
            for (int pass = 0; pass < 2; ++pass)
            {
                assert(history.Save());
                history.Load();
                const auto& current = history.GetTodayTraffic();
                assert(history.Size() == 1 && !current.mixed && current.splitIncomplete);
                assert(current.up_kBytes == 0 && current.down_kBytes == total);
                assert(!TrafficHistorySnapshot::MakeDay(today, current).uploadKiB);
                std::ifstream saved{path};
                std::string line;
                assert(std::getline(saved, line) && line == "lines: \"1\"");
                assert(std::getline(saved, line) && line.substr(11) == amount);
            }
        }

        // Move the normalized day across midnight without changing the system clock.
        auto& closing = history.GetTodayTraffic();
        closing.year = static_cast<int>(previous.year());
        closing.month = static_cast<unsigned>(previous.month());
        closing.day = static_cast<unsigned>(previous.day());
        history.OnDateChanged();
        assert(history.Save());
        history.Load();
        const auto rolled = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
        assert(rolled.size() == 2 && rolled.front().totalKiB == total && !rolled.front().uploadKiB);
        assert(rolled.back().totalKiB == 0 && rolled.back().uploadKiB == 0);
    }

    // Once uploads start the original two-field format must retain both counters.
    {
        std::ofstream file{path};
        file << "lines: \"1\"\n";
        write(file, std::chrono::year_month_day{today}, "123");
    }
    history.Load();
    history.GetTodayTraffic().down_kBytes += 4;
    assert(history.Save());
    history.Load();
    assert(history.GetTodayTraffic().splitIncomplete && history.GetTodayTraffic().down_kBytes == 127);
    history.GetTodayTraffic().up_kBytes += 6;
    assert(history.Save());
    history.Load();
    assert(history.GetTodayUpTraffic() == 6 * 1024 && history.GetTodayDownTraffic() == 127 * 1024);

    // The loader also clears mixed on today, including zero and duplicate rows.
    {
        std::ofstream file{path};
        file << "lines: \"6\"\n";
        write(file, std::chrono::year_month_day{today}, "3/5");
        write(file, std::chrono::year_month_day{today}, "0");
        write(file, previous, "2/7");
        write(file, previous, "3/1");
        write(file, std::chrono::year_month_day{today - std::chrono::days{2}}, "1/2");
        write(file, std::chrono::year_month_day{today - std::chrono::days{2}}, "4");
    }
    history.Load();
    auto mixed = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
    assert(mixed.size() == 3 && mixed[0].totalKiB == 7 && !mixed[0].uploadKiB);
    assert(mixed[1].totalKiB == 13 && mixed[1].uploadKiB == 5);
    assert(mixed[2].totalKiB == 8 && !mixed[2].uploadKiB);
    history.GetTodayTraffic().up_kBytes += 6;
    TrafficHistorySnapshot::RefreshCurrent(mixed, today, history.GetTodayTraffic());
    assert(mixed.back().totalKiB == 14 && !mixed.back().uploadKiB);
    const auto nextDate = today + std::chrono::days{1};
    const auto next = std::chrono::year_month_day{nextDate};
    HistoryTraffic nextRecord{};
    nextRecord.year = static_cast<int>(next.year());
    nextRecord.month = static_cast<unsigned>(next.month());
    nextRecord.day = static_cast<unsigned>(next.day());
    nextRecord.mixed = false;
    auto tomorrow = TrafficHistorySnapshot::Build(nextDate, history.GetTraffics(), nextRecord);
    assert(tomorrow.size() == 4); // The record retains its provenance across a rollover.
    assert(!tomorrow[0].uploadKiB && tomorrow[1].uploadKiB == 5 && !tomorrow[2].uploadKiB);
    assert(tomorrow.back().date == nextDate && tomorrow.back().uploadKiB == 0);

    // The permissive loader can turn a missing direction into zero or wrap a sum.
    {
        std::ofstream file{path};
        file << "lines: \"4\"\n";
        write(file, std::chrono::year_month_day{today}, "0/0");
        write(file, previous, "7/");
        write(file, std::chrono::year_month_day{today - std::chrono::days{2}}, "-1/3");
        write(file, std::chrono::year_month_day{today - std::chrono::days{2}}, "2/4");
    }
    history.Load();
    auto invalid = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
    assert(invalid.size() == 3 && invalid[0].totalKiB == 8 && !invalid[0].uploadKiB);
    assert(invalid[1].totalKiB == 7 && !invalid[1].uploadKiB);
    assert(invalid.back().uploadKiB == 0 && !history.Save());

    // Do not rewrite an incomplete body, an unfinished split, or an unrepresentable amount.
    for (const auto* tail : { "", "2001/01/", "2001/01/01 7/", "2001/01/01 9223372036854775808",
        "2001/01/01 9223372036854775807/0\n2001/01/01 1/0" })
    {
        const std::string contents = std::string{ "lines: \"2\"\n" } + tail;
        {
            std::ofstream file{path, std::ios::binary};
            file << contents;
        }
        history.Load();
        assert(!history.Save());
        std::ifstream unchanged{path, std::ios::binary};
        const std::string original{ std::istreambuf_iterator<char>{unchanged}, std::istreambuf_iterator<char>{} };
        assert(original == contents);
    }

    // Missing, damaged and oversized headers must not be normalized into a new file.
    for (const auto* damaged : { "", "2025/01/01 1/2\n", "lines: \"-1\"\n", "lines:\" 1\"",
        "lines: \"18446744073709551616\"\n", "lines:\t\"4\"\n", "lines: \"1\"\n2025/1x/01 1/2",
        "lines: \"1\"\n2025/02/29 0/0", "lines: \"1\"\n2024/02/29x2/3" })
    {
        {
            std::ofstream file{path, std::ios::binary};
            file << damaged;
        }
        history.Load();
        assert(!history.Save());
    }
    for (const auto* header : { "lines:\"0\"", "lines: \t\"0\" ", "\xEF\xBB\xBFlines: \"0\"" })
    {
        {
            std::ofstream file{path, std::ios::binary};
            file << header << "\r\n";
        }
        history.Load();
        assert(history.Size() == 1 && history.Save());
    }

    // The signed live byte counter can hold exactly (2^53 - 1) KiB per direction.
    {
        std::ofstream file{path};
        file << "lines: \"1\"\n";
        write(file, std::chrono::year_month_day{today}, "9007199254740992/4");
    }
    history.Load();
    assert(history.GetTodayUpTraffic() == 0 && history.GetTodayDownTraffic() == 4096);
    assert(history.GetTodayTraffic().splitIncomplete && !history.Save());
    {
        std::ofstream file{path};
        file << "lines: \"2\"\n\n"; // Old incremental saves could overstate the count.
        write(file, std::chrono::year_month_day{today}, "9007199254740991/0");
    }
    history.Load();
    assert(history.GetTodayUpTraffic() == LLONG_MAX - 1023 && history.Save());
    ++history.GetTodayTraffic().up_kBytes;
    assert(!history.Save());

    // A previous first-line zero day remains a known record when today is elsewhere.
    {
        std::ofstream file{path};
        file << "lines: \"2\"\n";
        write(file, previous, "0/0");
        write(file, std::chrono::year_month_day{today}, "1/2");
    }
    history.Load();
    assert(history.Size() == 2 && history.GetHistoryTraffics().front().kBytes() == 0);
    assert(history.GetTodayTraffic().kBytes() == 3);
    const std::filesystem::path backupPath{path.wstring() + L".bak"};
    {
        std::ofstream file{backupPath};
        file << "lines: \"3\"\n";
        write(file, std::chrono::year_month_day{today}, "0/8");
        write(file, std::chrono::year_month_day{today - std::chrono::days{2}}, "4/9");
        write(file, std::chrono::year_month_day{today - std::chrono::days{3}}, "7");
    }
    assert(history.RecoverLargerBackup() == 2);
    auto merged = TrafficHistorySnapshot::Build(today, history.GetHistoryTraffics(), history.GetTodayTraffic());
    assert(merged.size() == 4 && merged[0].totalKiB == 7 && !merged[0].uploadKiB);
    assert(merged[1].totalKiB == 13 && merged[1].uploadKiB == 4);
    assert(merged[2].totalKiB == 0 && merged[2].uploadKiB == 0);
    assert(merged[3].totalKiB == 9 && merged[3].uploadKiB == 1);
    assert(history.Save(true));
    const auto bytes = [](const std::filesystem::path& path) {
        std::ifstream file{path, std::ios::binary};
        return std::string{std::istreambuf_iterator<char>{file}, std::istreambuf_iterator<char>{}};
    };
    assert(bytes(path) == bytes(backupPath));
    {
        std::ofstream file{backupPath};
        file << "lines: \"6\"\n";
        write(file, std::chrono::year_month_day{today}, "5/1");
        for (int i = 1; i < 6; ++i)
            write(file, std::chrono::year_month_day{today - std::chrono::days{i}}, i == 5 ? "8/" : "2/3");
    }
    const auto damagedBackup = bytes(backupPath);
    history.Load();
    assert(history.RecoverLargerBackup() == 0); // Both size gates pass, but one row is truncated.
    assert(history.GetTodayUpTraffic() == 1024 && history.GetTodayDownTraffic() == 8 * 1024);
    history.GetTodayTraffic().up_kBytes += 2;
    assert(history.Save(true) && bytes(backupPath) == damagedBackup);
    history.Load();
    assert(history.GetTodayUpTraffic() == 3 * 1024 && history.GetTodayDownTraffic() == 8 * 1024);
    {
        std::ofstream file{backupPath};
        file << "lines: \"1\"\n"; // the count gate must still apply with a stale small count
        for (int i = 0; i < 9; ++i)
            write(file, std::chrono::year_month_day{today - std::chrono::days{i}}, "90/90");
    }
    assert(history.RecoverLargerBackup() == 0 && history.GetTodayUpTraffic() == 3 * 1024);
    const auto intactBackup = bytes(backupPath);
    const auto lockedBackup = CreateFileW(backupPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    assert(lockedBackup != INVALID_HANDLE_VALUE);
    assert(!history.Save(true));
    CloseHandle(lockedBackup);
    assert(bytes(backupPath) == intactBackup && !std::filesystem::exists(backupPath.wstring() + L".saving"));
    {
        std::ofstream pending{std::filesystem::path{backupPath.wstring() + L".saving"}};
        pending << "interrupted copy";
    }
    assert(history.Save(true) && bytes(backupPath) == bytes(path));
    assert(!std::filesystem::exists(backupPath.wstring() + L".saving"));
    {
        std::ofstream damaged{path};
        damaged << "lines: \"3\"\n2001/01/01 73/";
    }
    const auto validBackup = bytes(backupPath), brokenMain = bytes(path);
    history.Load();
    history.RecoverLargerBackup();
    assert(!history.Save(true) && bytes(path) == brokenMain && bytes(backupPath) == validBackup);
    std::filesystem::remove(backupPath);
    // A periodic save immediately after midnight must include the day that
    // just ended, even when yesterday was the second line on disk.
    CHistoryTrafficFile rollover{path.wstring()};
    auto& ending = rollover.GetTodayTraffic();
    ending.year = static_cast<int>(previous.year());
    ending.month = static_cast<unsigned>(previous.month());
    ending.day = static_cast<unsigned>(previous.day());
    ending.up_kBytes = 111;
    ending.down_kBytes = 222;
    ending.mixed = false;
    assert(rollover.Save());
    rollover.OnDateChanged();
    rollover.GetTodayTraffic().down_kBytes = 45;
    assert(rollover.Save());
    history.Load();
    assert(history.GetTodayTraffic().kBytes() == 45);
    assert(history.GetHistoryTraffics().size() == 1);
    assert(history.GetHistoryTraffics().front().kBytes() == 333);
    const auto before = history.GetTraffics();
    history.GetTodayTraffic().up_kBytes = 9;
    assert(before.front().kBytes() == 45 && history.GetTraffics().front().kBytes() == 54);
    const auto reader = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    assert(reader != INVALID_HANDLE_VALUE);
    assert(!history.Save());
    CloseHandle(reader);
    CHistoryTrafficFile previousFile{path.wstring()};
    previousFile.Load();
    assert(previousFile.GetTodayTraffic().kBytes() == 45);
    assert(history.Save());
    const auto exclusive = CreateFileW(path.c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    assert(exclusive != INVALID_HANDLE_VALUE);
    CHistoryTrafficFile busy{path.wstring()};
    busy.Load();
    auto unavailable = TrafficHistorySnapshot::Build(today, busy.GetHistoryTraffics(), busy.GetTodayTraffic());
    assert(unavailable.size() == 1 && !unavailable.front().uploadKiB);
    CloseHandle(exclusive);
    assert(!busy.Save()); // Never replace existing history with a failed read.
    busy.Load();
    assert(busy.GetTodayTraffic().kBytes() == 54);
    assert(busy.GetHistoryTraffics().front().kBytes() == 333);
    assert(busy.Save());
    std::filesystem::remove(path);
    CHistoryTrafficFile fresh{path.wstring()};
    fresh.Load();
    auto initial = TrafficHistorySnapshot::Build(today, fresh.GetHistoryTraffics(), fresh.GetTodayTraffic());
    assert(initial.size() == 1 && initial.front().uploadKiB == 0);
    assert(fresh.Save());
    std::filesystem::remove(path);
}
