#include "stdafx.h"
#include "AdapterCommon.h"
#include "NetworkCounters.h"


void CAdapterCommon::GetAdapterInfo(vector<NetWorkConection>& adapters)
{
	adapters.clear();
    std::vector<BYTE> bytes(sizeof(IP_ADAPTER_INFO));
    for (int attempt = 0; attempt < 3; ++attempt)
    {
        auto* info = reinterpret_cast<IP_ADAPTER_INFO*>(bytes.data());
        auto size = static_cast<ULONG>(bytes.size());
        const auto result = GetAdaptersInfo(info, &size);
        if (result == ERROR_BUFFER_OVERFLOW && size > bytes.size())
        {
            bytes.resize(size);
            continue;
        }
        if (result != ERROR_SUCCESS) break;
        for (const auto* current = info; current; current = current->Next)
        {
            NetWorkConection connection;
            connection.interfaceIndex = current->Index;
            connection.description = current->Description;
            connection.ip_address = CCommon::StrToUnicode(current->IpAddressList.IpAddress.String);
            connection.subnet_mask = CCommon::StrToUnicode(current->IpAddressList.IpMask.String);
            connection.default_gateway = CCommon::StrToUnicode(current->GatewayList.IpAddress.String);

            adapters.push_back(connection);
        }
        break;
    }
}

void CAdapterCommon::RefreshIpAddress(vector<NetWorkConection>& adapters)
{
	vector<NetWorkConection> adapters_tmp;
	GetAdapterInfo(adapters_tmp);
	for (const auto& adapter_tmp : adapters_tmp)
	{
		for (auto& adapter : adapters)
		{
			if (adapter.interfaceIndex == adapter_tmp.interfaceIndex)
			{
				adapter.ip_address = adapter_tmp.ip_address;
				adapter.subnet_mask = adapter_tmp.subnet_mask;
				adapter.default_gateway = adapter_tmp.default_gateway;
			}
		}
	}
}

namespace
{
    void BindRow(NetWorkConection& adapter, int slot, const MIB_IFROW& row)
    {
        adapter.index = slot;
        adapter.interfaceIndex = row.dwIndex;
        adapter.in_bytes = row.dwInOctets;
        adapter.out_bytes = row.dwOutOctets;
        adapter.description_2 = reinterpret_cast<const char*>(row.bDescr);
    }
}

void CAdapterCommon::GetIfTableInfo(vector<NetWorkConection>& adapters, const NetworkTable& table)
{
    for (auto& adapter : adapters)
    {
        const int slot = table.Slot(adapter.interfaceIndex, adapter.description);
        if (slot >= 0) BindRow(adapter, slot, table.Rows()[slot]);
        else adapter.index = -1;
    }
    std::erase_if(adapters, [](const auto& item) { return item.index < 0; });
}

void CAdapterCommon::GetAllIfTableInfo(vector<NetWorkConection>& adapters, const NetworkTable& table)
{
    adapters.clear();
    for (const auto& row : table.Rows())
    {
        NetWorkConection connection;
        BindRow(connection, static_cast<int>(adapters.size()), row);
        connection.description = connection.description_2;
        adapters.push_back(std::move(connection));
    }
    RefreshIpAddress(adapters);
}
