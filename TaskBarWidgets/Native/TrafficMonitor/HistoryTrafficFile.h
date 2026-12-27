#pragma once
#include "CommonData.h"
class CHistoryTrafficFile
{
public:
	CHistoryTrafficFile(const wstring& file_path);
	~CHistoryTrafficFile();

	bool Save(bool includeBackup = false) const;
	size_t Load(); // Returns the declared count, which can differ from the normalized Size().
	size_t RecoverLargerBackup();
	void Merge(const CHistoryTrafficFile& history_traffic, bool ignore_same_data = false);		//合并另一个CHistoryTrafficFile对象。如果ignore_same_data为true，则忽略相同日期的项，否则将相同日期的流量数据相加
	void OnDateChanged();		//日期改变时调用，将今天的记录移到历史记录，创建新的今天的记录

	const wstring& GetFilePath() const { return m_file_path; }
	const void SetFilePath(const wstring& file_path) { m_file_path = file_path; }
	
	// 统计对话框持有独立快照，避免采样时改写现有行。
	deque<HistoryTraffic> GetTraffics() const;

	// 获取今天的记录（第一条）
	HistoryTraffic& GetTodayTraffic() { return m_today_traffic; }
	const HistoryTraffic& GetTodayTraffic() const { return m_today_traffic; }
	
	// 获取历史记录链表
	const list<HistoryTraffic>& GetHistoryTraffics() const { return m_history_traffics; }
	
	__int64 GetTodayUpTraffic() const { return m_today_up_traffic; }
	__int64 GetTodayDownTraffic() const { return m_today_down_traffic; }
	size_t Size() const { return m_size; }

private:
	void NormalizeData();		//将历史流量数据排序并合并相同项
	void WriteTrafficRecord(ofstream& file, const HistoryTraffic& traffic) const;	//写入一条流量记录到文件
	HistoryTraffic CreateTodayTraffic() const;	//创建今天的记录（日期为当前日期，流量为0）

private:
	wstring m_file_path;
	bool m_keep_backup{}; // Never replace an unreadable backup with a smaller history.
	bool m_read_complete{ true }; // A failed read must never replace an existing history.
	HistoryTraffic m_today_traffic;        // 今天的记录（单独存储，频繁更新）
	list<HistoryTraffic> m_history_traffics;	// 历史记录链表（按日期从大到小排序）
	__int64 m_today_up_traffic{};	//今天已使用的上传流量
	__int64 m_today_down_traffic{};	//今天已使用的下载流量
	size_t m_size{};				//流量数据的数量
};

