#pragma once
#include "Common.h"

class NetworkTable;

//保存一个网络连接信息
struct NetWorkConection
{
	unsigned int interfaceIndex{};
	int index{ -1 };			//该连接在MIB_IFTABLE中的索引
	string description;		//网络描述（获取自GetAdapterInfo）
	string description_2;	//网络描述（获取自GetIfTable）
	unsigned int in_bytes{};	//初始时已接收字节数
	unsigned int out_bytes{};	//初始时已发送字节数
	wstring ip_address{ L"-.-.-.-" };	//IP地址
	wstring subnet_mask{ L"-.-.-.-" };	//子网掩码
	wstring default_gateway{ L"-.-.-.-" };	//默认网关
};

class CAdapterCommon
{
public:
	//获取网络连接列表，填充网络描述、IP地址、子网掩码、默认网关信息
	static void GetAdapterInfo(vector<NetWorkConection>& adapters);

	//刷新网络连接列表中的IP地址、子网掩码、默认网关信息
	static void RefreshIpAddress(vector<NetWorkConection>& adapters);

	//获取网络列表中每个网络连接的MIB_IFTABLE中的索引、初始时已接收/发送字节数的信息
	static void GetIfTableInfo(vector<NetWorkConection>& adapters, const NetworkTable& table);
	static void GetAllIfTableInfo(vector<NetWorkConection>& adapters, const NetworkTable& table);
};
