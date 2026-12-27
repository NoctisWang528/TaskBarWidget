#include "stdafx.h"
#include "HistoryTrafficFile.h"
#include "Common.h"
#include <cerrno>
#include <charconv>
#include <chrono>
#include <string_view>
#include <climits>
#include <cstdlib>

namespace
{
	bool ReadDeclaredCount(std::string_view header, size_t& count)
	{
		if (header.starts_with("\xEF\xBB\xBF")) header.remove_prefix(3);
		if (!header.starts_with("lines:")) return false;
		const auto quote = header.find_first_not_of(" \t", 6);
		if (quote == string::npos || header[quote] != '"') return false;
		const auto end = header.find('"', quote + 1);
		if (end == string::npos || header.find_first_not_of(" \t\r", end + 1) != string::npos) return false;
		const auto digits = std::from_chars(header.data() + quote + 1, header.data() + end, count);
		return digits.ec == std::errc{} && digits.ptr == header.data() + end;
	}

	bool ReadDate(std::string_view line, HistoryTraffic& traffic)
	{
		if (line.size() < 12 || line[4] != '/' || line[7] != '/' || (line[10] != ' ' && line[10] != '\t'))
			return false;
		const auto field = [&](size_t offset, size_t width, auto& value) {
			const auto start = line.data() + offset;
			const auto digits = std::from_chars(start, start + width, value);
			return digits.ec == std::errc{} && digits.ptr == start + width;
		};
		if (!field(0, 4, traffic.year) || !field(5, 2, traffic.month) || !field(8, 2, traffic.day) ||
			traffic.year < 1900 || traffic.year > 3000) return false;
		const auto date = std::chrono::year{static_cast<int>(traffic.year)} /
			static_cast<unsigned>(traffic.month) / static_cast<unsigned>(traffic.day);
		return date.ok();
	}

	// Preserve permissive historical totals, but never infer a direction
	// from a missing, negative, overflowing or partly numeric field.
	unsigned __int64 ReadAmount(const string& field, bool& incomplete, bool& records_complete)
	{
		__int64 value{};
		const auto end = field.data() + field.size();
		const auto parsed = std::from_chars(field.data(), end, value);
		if (parsed.ec == std::errc{} && parsed.ptr == end && value >= 0)
			return static_cast<unsigned __int64>(value);
		incomplete = true;
		// Keep the legacy numeric prefix for display. Never rewrite a missing or damaged amount.
		char* tail{};
		errno = 0;
		const auto legacy = std::strtoll(field.c_str(), &tail, 10);
		if (errno == ERANGE || legacy < 0 || tail == field.c_str() ||
			field.find_first_not_of(" \t\r", tail - field.c_str()) != string::npos)
			records_complete = false;
		return static_cast<unsigned __int64>(legacy);
	}

	void Accumulate(HistoryTraffic& sum, const HistoryTraffic& part, bool& read_complete)
	{
		const auto up = sum.up_kBytes + part.up_kBytes;
		const auto down = sum.down_kBytes + part.down_kBytes;
		// Each counter must survive the signed decimal reader on the next load.
		const bool overflow = up < sum.up_kBytes || down < sum.down_kBytes || up > LLONG_MAX || down > LLONG_MAX;
		if (overflow) read_complete = false;
		sum.splitIncomplete |= part.splitIncomplete || part.mixed || sum.mixed || overflow;
		sum.up_kBytes = up;
		sum.down_kBytes = down;
		sum.mixed = false;
	}
}

CHistoryTrafficFile::CHistoryTrafficFile(const wstring& file_path)
	: m_file_path(file_path)
{
}

CHistoryTrafficFile::~CHistoryTrafficFile()
{
}

HistoryTraffic CHistoryTrafficFile::CreateTodayTraffic() const
{
	SYSTEMTIME current_time;
	GetLocalTime(&current_time);
	HistoryTraffic today_traffic;
	today_traffic.year = current_time.wYear;
	today_traffic.month = current_time.wMonth;
	today_traffic.day = current_time.wDay;
	today_traffic.up_kBytes = 0;
	today_traffic.down_kBytes = 0;
	today_traffic.mixed = false;
	return today_traffic;
}

void CHistoryTrafficFile::WriteTrafficRecord(ofstream& file, const HistoryTraffic& traffic) const
{
	char buff[64];
	// Normalization clears mixed. A single total is still lossless until an upload is recorded.
	if (traffic.mixed || (traffic.splitIncomplete && traffic.up_kBytes == 0))
	{
		sprintf_s(buff, "%.4d/%.2d/%.2d %llu", traffic.year, traffic.month, 
			traffic.day, traffic.down_kBytes);
	}
	else
	{
		sprintf_s(buff, "%.4d/%.2d/%.2d %llu/%llu", traffic.year, traffic.month, 
			traffic.day, traffic.up_kBytes, traffic.down_kBytes);
	}
	file << buff << "\n";
}

deque<HistoryTraffic> CHistoryTrafficFile::GetTraffics() const
{
	deque<HistoryTraffic> result(m_history_traffics.begin(), m_history_traffics.end());
	result.push_front(m_today_traffic);
	return result;
}

bool CHistoryTrafficFile::Save(bool includeBackup) const
{
	if (!m_read_complete || m_today_traffic.up_kBytes > LLONG_MAX / 1024 ||
		m_today_traffic.down_kBytes > LLONG_MAX / 1024) return false;
	const auto temporary = m_file_path + L".saving";
	if (GetFileAttributesW(temporary.c_str()) != INVALID_FILE_ATTRIBUTES && (GetFileAttributesW(temporary.c_str()) & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
	ofstream file{ temporary };
	if (!file.is_open())
	{
		return false;
	}

	char buff[64];
	
	// 第一行：总记录数（今天的记录 + 历史记录）
	size_t total_size = 1 + m_history_traffics.size();
	sprintf_s(buff, "lines: \"%u\"", static_cast<unsigned int>(total_size));
	file << buff << "\n";

	// 第二行：今天的记录
	WriteTrafficRecord(file, m_today_traffic);

	// 第三行及之后：历史记录链表
	for (const auto& history_traffic : m_history_traffics)
	{
		WriteTrafficRecord(file, history_traffic);
	}

	file.flush();
	const bool written = file.good();
	file.close();
	if (!written || !file.good() || !MoveFileExW(temporary.c_str(), m_file_path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
	{ DeleteFileW(temporary.c_str()); return false; }
	if (includeBackup && !m_keep_backup)
	{
		const auto backup = m_file_path + L".bak";
		// The primary was committed first. A failed copy must leave the old backup intact.
		const auto pending = backup + L".saving";
		// A crash can strand our temporary copy. Unlink only this regular
		// file, never write through a link or touch the previous backup.
		const auto attributes = GetFileAttributesW(pending.c_str());
		if (attributes != INVALID_FILE_ATTRIBUTES &&
			((attributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) || !DeleteFileW(pending.c_str())))
			return false;
		if (!CopyFileW(m_file_path.c_str(), pending.c_str(), TRUE)) return false;
		if (!MoveFileExW(pending.c_str(), backup.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
		{
			DeleteFileW(pending.c_str());
			return false;
		}
	}
	return true;
}

size_t CHistoryTrafficFile::Load()
{
	size_t declared{};
	m_today_traffic = HistoryTraffic{}; // 初始化今天的记录
	m_history_traffics.clear(); // 清空历史记录链表

	ifstream file{ m_file_path };
	string current_line, temp;
	HistoryTraffic traffic;
	bool records_complete = true;
	bool is_first_data_line = true; // 标记是否是第一条数据行（今天的记录）
	
	if (file.is_open())
	{
		// Older incremental saves can leave a stale count. Reject an invalid
		// header or an entirely missing body, not a historical count mismatch.
		records_complete = std::getline(file, current_line) && ReadDeclaredCount(current_line, declared);

		while (std::getline(file, current_line))
		{
			if (current_line.find_first_not_of(" \t\r") == string::npos) continue;
			if (!ReadDate(current_line, traffic))
			{
				records_complete = false;
				continue;
			}

			size_t separator_index = current_line.find(L'/', 11);
			traffic.mixed = (separator_index == string::npos);
			traffic.splitIncomplete = traffic.mixed;
			if (traffic.mixed)
			{
				temp = current_line.substr(11);
				traffic.down_kBytes = ReadAmount(temp, traffic.splitIncomplete, records_complete);
				traffic.up_kBytes = 0;
			}
			else
			{
				temp = current_line.substr(11, separator_index - 11);
				traffic.up_kBytes = ReadAmount(temp, traffic.splitIncomplete, records_complete);
				temp = current_line.substr(separator_index + 1);
				traffic.down_kBytes = ReadAmount(temp, traffic.splitIncomplete, records_complete);
			}
			
			if (is_first_data_line)
			{
				m_today_traffic = traffic;
				is_first_data_line = false;
			}
			else
			{
				m_history_traffics.push_back(traffic);
			}
		}
		m_read_complete = file.eof() && !file.bad();
		if (is_first_data_line && (declared > 0 || !records_complete)) m_read_complete = false;
	}
	else
	{
		const auto attributes = GetFileAttributesW(m_file_path.c_str());
		const auto error = GetLastError();
		m_read_complete = attributes == INVALID_FILE_ATTRIBUTES &&
			(error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND);
	}

	const bool read_failed = !m_read_complete;
	NormalizeData();
	if (read_failed)
	{
		m_today_traffic.splitIncomplete = true;
		for (auto& row : m_history_traffics) row.splitIncomplete = true;
	}
	// A malformed row prevents replacement without hiding valid directions on other dates.
	m_read_complete &= records_complete;
	return declared;
}

size_t CHistoryTrafficFile::RecoverLargerBackup()
{
	CHistoryTrafficFile backup{m_file_path + L".bak"};
	const size_t declared = backup.Load();
	m_keep_backup = !backup.m_read_complete;
	// Preserve the two original gates: declared count, then count after
	// discarding future dates and normalizing duplicates. Parse only once.
	const size_t before = Size();
	if (m_keep_backup || declared <= before || backup.Size() <= before) return 0;
	Merge(backup, true);
	return Size() > before ? Size() - before : 0;
}

void CHistoryTrafficFile::Merge(const CHistoryTrafficFile& history_traffic, bool ignore_same_data)
{
	// A partial recovery must not contaminate a healthy primary.
	if (!history_traffic.m_read_complete) return;
	HistoryTraffic today_traffic = CreateTodayTraffic();

	// 合并今天的记录（只合并日期相同的）
	// 注意：如果 ignore_same_data=true，说明是从备份恢复，应该取较大的值而不是累加，避免重复累加
	if (HistoryTraffic::DateEqual(m_today_traffic, history_traffic.m_today_traffic))
	{
		if (ignore_same_data)
		{
			// 从备份恢复时，取较大的值（避免重复累加）
			// 备份文件通常是程序退出时的完整数据，当前文件可能是程序启动后的不完整数据
			m_today_traffic.splitIncomplete |= history_traffic.m_today_traffic.splitIncomplete;
			if (history_traffic.m_today_traffic.up_kBytes > m_today_traffic.up_kBytes)
			{
				m_today_traffic.up_kBytes = history_traffic.m_today_traffic.up_kBytes;
			}
			if (history_traffic.m_today_traffic.down_kBytes > m_today_traffic.down_kBytes)
			{
				m_today_traffic.down_kBytes = history_traffic.m_today_traffic.down_kBytes;
			}
		}
		else
		{
			// 正常合并时，累加数据
			Accumulate(m_today_traffic, history_traffic.m_today_traffic, m_read_complete);
		}
	}

	// 合并历史记录链表
	for (const HistoryTraffic& traffic : history_traffic.m_history_traffics)
	{
		// 跳过"未来"的记录（系统时间可能被调整了）
		if (HistoryTraffic::DateGreater(traffic, today_traffic))
		{
			continue; // 跳过"未来"的记录
		}

		if (ignore_same_data)
		{
			// 如果要忽略相同日期的项，使用线性查找（list不支持随机访问）
			auto it = std::find_if(m_history_traffics.begin(), m_history_traffics.end(),
				[&traffic](const HistoryTraffic& existing) {
					return HistoryTraffic::DateEqual(existing, traffic);
				});
			if (it != m_history_traffics.end())
			{
				continue; // 找到相同日期的记录，跳过
			}
		}
		m_history_traffics.push_back(traffic);
	}
	
	NormalizeData();
}

void CHistoryTrafficFile::OnDateChanged()
{
	// 日期改变时，将今天的记录移到历史记录链表的前面，然后创建新的今天的记录
	
	// 如果今天的记录有数据，将其移到历史记录链表
	if (m_today_traffic.year > 0 && m_today_traffic.month > 0 && m_today_traffic.day > 0)
	{
		m_history_traffics.push_front(m_today_traffic);
		// 立即排序，确保数据一致性（按日期从大到小）
		if (m_history_traffics.size() >= 2)
		{
			m_history_traffics.sort(HistoryTraffic::DateGreater);
		}
	}
	
	// 创建新的今天的记录
	m_today_traffic = CreateTodayTraffic();
	
	// 更新统计
	m_today_up_traffic = 0;
	m_today_down_traffic = 0;
	m_size = 1 + m_history_traffics.size();
}

void CHistoryTrafficFile::NormalizeData()
{
	HistoryTraffic today_traffic = CreateTodayTraffic();

	// Include an old first-line record in the same normalization as all other past days.
	// This also preserves explicitly recorded zero days when another line contains today.
	if (!HistoryTraffic::DateEqual(m_today_traffic, today_traffic))
	{
		if (m_today_traffic.year > 0 && m_today_traffic.month > 0 && m_today_traffic.day > 0
			&& !HistoryTraffic::DateGreater(m_today_traffic, today_traffic))
			m_history_traffics.push_back(m_today_traffic);
		m_today_traffic = today_traffic;
	}

	// 先对历史记录链表排序（按日期从大到小），以便后续查找和合并
	if (m_history_traffics.size() >= 2)
	{
		m_history_traffics.sort(HistoryTraffic::DateGreater);

		// 合并相同日期的记录
		auto it = m_history_traffics.begin();
		while (it != m_history_traffics.end())
		{
			auto next_it = it;
			++next_it;
			if (next_it != m_history_traffics.end() && HistoryTraffic::DateEqual(*it, *next_it))
			{
				Accumulate(*it, *next_it, m_read_complete);
				m_history_traffics.erase(next_it);
			}
			else
			{
				++it;
			}
		}
	}

	// 清理日期晚于当前日期的历史记录（系统时间可能被调整了）
	// 历史记录应该都是过去的日期，不应该有未来的日期
	if (!m_history_traffics.empty())
	{
		auto it = m_history_traffics.begin();
		while (it != m_history_traffics.end())
		{
			// 如果历史记录的日期晚于今天，说明是"未来"的记录，应该删除
			if (HistoryTraffic::DateGreater(*it, today_traffic))
			{
				it = m_history_traffics.erase(it);
			}
			else
			{
				++it;
			}
		}
	}

	// 如果 m_today_traffic 的日期也晚于当前日期，说明系统时间被调整了，应该重置
	if (HistoryTraffic::DateGreater(m_today_traffic, today_traffic))
	{
		// 如果今天的记录有数据，应该将其移到历史记录（但日期晚于今天，会被上面的清理逻辑删除）
		// 直接重置为今天的记录
		m_today_traffic = today_traffic;
	}

	// 在历史记录中查找今天的记录（可能历史记录中包含了今天的数据）
	auto it = std::find_if(m_history_traffics.begin(), m_history_traffics.end(),
		[&today_traffic](const HistoryTraffic& traffic) {
			return HistoryTraffic::DateEqual(traffic, today_traffic);
		});

	if (it != m_history_traffics.end())
	{
		// 历史记录中找到了今天的记录
		if (HistoryTraffic::DateEqual(m_today_traffic, today_traffic))
		{
			// 如果 m_today_traffic 也是今天的，合并数据（避免数据丢失）
			Accumulate(m_today_traffic, *it, m_read_complete);
		}
		else
		{
			// 如果 m_today_traffic 不是今天的，用历史记录中的替换
			m_today_traffic = *it;
		}
		// 从历史记录中删除今天的记录（因为应该只在 m_today_traffic 中）
		m_history_traffics.erase(it);
	}
	else if (!HistoryTraffic::DateEqual(m_today_traffic, today_traffic))
	{
		// 历史记录中没有今天的记录，且 m_today_traffic 也不是今天的
		// 如果 m_today_traffic 有数据，应该将其移到历史记录链表
		if (m_today_traffic.year > 0 && m_today_traffic.month > 0 && m_today_traffic.day > 0)
		{
			m_history_traffics.push_front(m_today_traffic);
			// 重新排序（因为插入了新记录）
			if (m_history_traffics.size() >= 2)
			{
				m_history_traffics.sort(HistoryTraffic::DateGreater);
			}
		}
		// 创建新的今天的记录
		m_today_traffic = today_traffic;
	}

	// 更新今天的流量统计
	const auto to_bytes = [this](unsigned __int64 kib) -> __int64
	{
		if (kib <= LLONG_MAX / 1024) return static_cast<__int64>(kib) * 1024;
		m_read_complete = false;
		m_today_traffic.splitIncomplete = true;
		return 0;
	};
	m_today_up_traffic = to_bytes(m_today_traffic.up_kBytes);
	m_today_down_traffic = to_bytes(m_today_traffic.down_kBytes);
	m_today_traffic.mixed = false;

	// 更新总记录数
	m_size = 1 + m_history_traffics.size();
}
