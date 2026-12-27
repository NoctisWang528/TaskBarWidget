#include "SelfTests.h"
#include "../ExtraKeyboard.h"
#include "../KeyboardAdvanced.h"
#include "../HeadsetController.h"
#include "../ExtraMouse.h"
#include "../Protocol.h"
#include "../ReportBytes.h"
#include <iostream>
#include <algorithm>
#include <stdexcept>
using namespace peripheral;
namespace
{
void Check(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}
Candidate Mouse(Protocol protocol)
{
    Candidate c; c.protocol = protocol; c.vid = 0x3554; c.pid = 0xfb3e; c.mi = 1; c.page = 0xff02; c.usage = 2;
    c.pointer = true; c.path = "synthetic-channel"; c.physical = "synthetic-container";
    c.input = c.output = 17;
    c.layout.valid = true; c.layout.bytes[{Report::Input,8}] = 17; c.layout.bytes[{Report::Output,8}] = 17;
    return c;
}
void AtkNkFf05Tests()
{
    auto c = Mouse(Protocol::None);
    c.vid = 0x373b; c.mi = 2; c.page = 0xff05; c.usage = 1;
    c.input = c.output = 64;
    c.layout.bytes[{Report::Input,8}] = c.layout.bytes[{Report::Output,8}] = 64;
    for (bool wired : {false, true})
    {
        c.pid = wired ? 0x1223 : 0x1216;
        c.path = wired ? R"(\\?\hid#vid_373b&pid_1223&mi_02&col02#test)" :
            R"(\\?\hid#vid_373b&pid_1216&mi_02&col04#test)";
        Check(KnownIdentity(c.vid,c.pid) && NeedsDescriptor(c.vid,c.pid) &&
            Classify(c) == Protocol::Nordic && c.wired == wired, "NK FF05 exact endpoint");
        auto bad = c;
        bad.path.replace(bad.path.find("col0"), 5, wired ? "col04" : "col02");
        Check(Classify(bad) == Protocol::None, "NK FF05 swapped collection");
        bad = c; bad.mi = 1; Check(Classify(bad) == Protocol::None, "NK FF05 wrong MI");
        bad = c; bad.pid = 0xffff; Check(Classify(bad) == Protocol::None, "NK FF05 unknown PID");
        bad = c; bad.page = 0xff02; bad.usage = 2; Check(Classify(bad) == Protocol::None, "NK excludes COMPX");
        bad = c; bad.usage = 2; Check(Classify(bad) == Protocol::None, "NK FF05 wrong usage");
        bad = c; bad.pointer = false; Check(Classify(bad) == Protocol::None, "NK requires physical mouse");
        bad = c; bad.output = 63; Check(Classify(bad) == Protocol::None, "NK FF05 short output");
        bad = c; bad.layout.bytes.erase({Report::Output,8});
        Check(Classify(bad) == Protocol::None, "NK FF05 missing output report");
        bad = c; bad.layout.bytes[{Report::Input,8}] = 63;
        Check(Classify(bad) == Protocol::None, "NK FF05 input descriptor mismatch");

        const auto query = BatteryQuery(c);
        Bytes expected = wired ? Bytes{8,0x7d,0x72,0,0,0,7,1} : Bytes{8,0x7d,0x72,2,0,1,7,1};
        expected.resize(64);
        Check(query.transport == Transport::Output && query.samples == 1 && query.replyLength == 64 &&
            query.packet == expected && !Decode(c,expected), "NK single 0107 read rejects echo");
        Bytes reply = wired ? Bytes{8,0x72,0,0x3b,0,7,1,77,0xa0,0x0f} : Bytes{8,0x72,0,5,0,7,1,53,0xd9,0x0e};
        reply.resize(64);
        auto reading = Decode(c,reply);
        Check(reading && reading->percentage == (wired ? 77 : 53) && !reading->charging, "NK FF05 battery only");
        for (int value : {0,1,2,100,101})
        {
            reply[7] = static_cast<unsigned char>(value);
            reading = Decode(c,reply);
            if (value == 2 || value == 100)
                Check(reading && reading->percentage == value && !reading->charging, "NK FF05 valid limits");
            else Check(!reading, "NK FF05 placeholder or invalid level");
        }
        reply[7] = 80;
        for (unsigned pos : {0u,1u,2u,4u,5u,6u})
        {
            auto invalid = reply; invalid[pos] ^= 8;
            Check(!Decode(c,invalid), "NK FF05 wrong report, status or register");
        }
        reply.pop_back(); Check(!Decode(c,reply), "NK FF05 truncated input");
    }
    c.pid = 0x1154; c.path = "legacy-wired";
    Check(Classify(c) == Protocol::Nordic && c.wired, "legacy Nordic wired admission");
    Bytes expected{8,0x7d,0x72,2,0,0,7,1}; expected.resize(64);
    Check(BatteryQuery(c).packet == expected, "legacy Nordic wired route preserved");
}
void StandardReportTests()
{
    Check(StandardCandidate("hid_device_system_keyboard") && StandardCandidate("hid_device_system_game") &&
        StandardCandidate("hid_device_other hid_device_up:000d_u:0005 hid_device"), "exact system or usage IDs");
    for (const auto* invalid : {"xhid_device_system_mouse", "hid_device_system_gamepad", "hid_device_up:000d_u:00020",
        "hid_device_up:000c_u:0001", "hid_device_up:000b_u:0004", "hid_device_up:ff00_u:0002", ""})
        Check(!StandardCandidate(invalid), "unrelated hardware ID");
    struct Usage { unsigned page, usage; const char* kind; };
    for (auto entry : {Usage{1,2,"mouse"}, Usage{1,6,"keyboard"}, Usage{1,4,"gamepad"}, Usage{1,5,"gamepad"},
        Usage{0xb,5,"headset"}, Usage{0xc,4,"microphone"}, Usage{0xc,5,"headset"},
        Usage{0xd,2,"pen"}, Usage{0xd,3,"pen"}, Usage{0xd,5,"touchpad"}})
    {
        Candidate c;
        c.vid=0xABCD; c.pid=0x1234; c.physical="fixture"; c.path="generic-collection";
        c.page=entry.page; c.usage=entry.usage; c.pointer=c.keyboard=true;
        Check(Classify(c)==Protocol::None, "a collection alone must not grant battery access");
        c.standard=true;
        Check(Classify(c)==Protocol::Standard && c.kind==entry.kind && BatteryQuery(c).packet.empty(),
            "standard battery collection kind or vendor query");
    }
    std::vector<StandardBattery> fields;
    for (unsigned link : {1u, 2u})
    {
        AddStandardBattery(fields, Report::Feature, 6, link, 3, 8);
        AddStandardBattery(fields, Report::Input, 6, link, 3, 8);
    }
    unsigned features = 0, inputs = 0;
    Bytes primary{3, 0, 68};
    auto sample = [&]()
    {
        features = inputs = 0;
        return StandardSample(fields, [&](Report type, unsigned id)
        {
            Check(id == 3, "only declared report IDs may be requested");
            if (type == Report::Feature) { ++features; return primary; }
            ++inputs;
            return Bytes{3, 31, 92};
        }, [](Report, unsigned page, unsigned link, Bytes& packet) -> std::optional<unsigned>
        {
            Check(page == 6 && link < packet.size(), "standard usage");
            return packet[link];
        });
    };
    auto result = sample();
    Check(result && result->components.size() == 2 && features == 1 && inputs == 0 &&
        result->components[0].percentage == 0 && result->components[1].percentage == 68,
        "one standard Feature read, zero is valid");
    primary[2] = 255;
    result = sample();
    Check(result && features == 1 && inputs == 1 && result->components[0].percentage == 0 &&
        result->components[1].percentage == 92, "only invalid fields fall back");
    primary[0] = 4;
    result = sample();
    Check(result && features == 1 && inputs == 1 && result->components[0].percentage == 31,
        "reject mismatched report ID, one shared Input read");
    primary.clear();
    AddStandardBattery(fields, Report::Input, 6, 1, 7, 8);
    result = sample();
    Check(result && features == 1 && inputs == 1 && !result->components[0].percentage &&
        result->components[1].percentage == 92, "ambiguous fallback must remain unknown");
    AddStandardBattery(fields, Report::Input, 6, 2, 6, 8);
    Check(!sample() && features == 1 && inputs == 0, "missing reports do not invent percentages");
    fields.clear();
    AddStandardBattery(fields, Report::Input, 0x85, 0, 0, 8);
    result = StandardSample(fields, [](Report, unsigned id) { return Bytes{static_cast<unsigned char>(id), 100}; },
        [](Report, unsigned, unsigned, Bytes& p) -> std::optional<unsigned> { return p[1]; });
    Check(result && result->role == "main" && result->percentage == 100, "unnumbered standard battery usage");
}
void IndependentChargeTests()
{
    for (const auto protocol : {Protocol::Sonix, Protocol::Pelta})
    {
        auto c = Mouse(protocol);
        auto primary = BatteryQuery(c, 0).packet, status = BatteryQuery(c, 1).packet;
        if (protocol == Protocol::Sonix)
        {
            primary[1] = status[1] = 1;
            primary[7] = 78; status[7] = 1;
        }
        else { primary[6] = 78; status[5] = 1; }
        std::string failure;
        unsigned calls = 0;
        auto collect = [&](const Bytes& secondary)
        {
            calls = 0;
            return CollectSamples(BatteryQuery(c), failure, [&](unsigned field, unsigned round)
            {
                ++calls;
                Check(field == (calls == 3 ? 1u : 0u) && round == (calls == 2 ? 1u : 0u), "primary validation must precede status");
                return Decode(c, field ? secondary : primary, field);
            });
        };
        auto valid = collect(status);
        Check(calls == 3 && valid && valid->percentage == 78 && valid->charging == true, "independent charge sample");
        for (const auto& missing : {Bytes{}, BatteryQuery(c, 1).packet, primary})
        {
            auto partial = collect(missing);
            Check(calls == 3 && partial && partial->percentage == 78 && !partial->charging.has_value(),
                "missing, echoed or mismatched status lost a confirmed battery");
        }
        primary.clear();
        Check(!collect(status) && calls == 1, "charge reply cannot replace missing battery");
    }
    std::string failure;
    auto crossed = CollectSamples(BatteryQuery(Mouse(Protocol::MhubV2)), failure, [](unsigned, unsigned round)
    {
        Reading sample; sample.percentage = 45; sample.peer = round ? "other" : "first";
        return std::optional<Reading>(sample);
    });
    Check(!crossed && failure == "target-changed-during-read", "independent charge path retained peer validation");
}
void PassiveReceiverTests()
{
    const auto fixture = [](unsigned vid, unsigned pid, const char* name, const char* path, bool mouse)
    {
        auto c = Mouse(Protocol::None);
        c.vid = vid; c.pid = pid; c.path = path; c.usbProduct = name; c.mi = 1;
        c.page = mouse ? 0xff1c : 0xff02; c.usage = mouse ? 0x92 : 2;
        c.input = mouse ? 64 : 20; c.output = c.input;
        c.layout.bytes = {{{Report::Input, mouse ? 4u : 0x13u}, c.input}};
        Check(Classify(c) == (mouse ? Protocol::Aula8kStatus : Protocol::VgnV3Status) &&
            c.kind == (mouse ? "mouse" : "keyboard") && NeedsDescriptor(vid, pid), "status channel admission");
        auto query = BatteryQuery(c);
        Check(query.transport == Transport::Passive && query.packet.empty() && query.samples == 1 &&
            !RequiresInputDrain(query.transport), "passive report cannot send or drain");
        auto bad = c; bad.mi = 2; Check(Classify(bad) == Protocol::None, "wrong MI");
        bad = c; bad.input--; Check(Classify(bad) == Protocol::None, "wrong status input caps");
        bad = c; bad.layout.bytes.clear(); Check(Classify(bad) == Protocol::None, "missing input report");
        bad = c; bad.usbProduct += "x"; Check(Classify(bad) == Protocol::None, "partial product name");
        bad = c; bad.path.replace(bad.path.find("pid_") + 4, 4, "ffff");
        Check(Classify(bad) == Protocol::None, "unrelated status path");
        return c;
    };
    for (auto c : {
        fixture(0x258a, 0x027b, "VXE V87 V2 2.4G Dongle", R"(\\?\hid#vid_258a&pid_027b&mi_01&col01#fixture)", false),
        fixture(0x391d, 0x2a01, "VGN N75 V2 2.4G Dongle", R"(\\?\hid#vid_391d&pid_2a01&mi_01&col01#fixture)", false),
        fixture(0x391d, 0x2a02, "VGN V108 2.4G Dongle", R"(\\?\hid#vid_391d&pid_2a02&mi_01&col01#fixture)", false) })
    {
        Bytes packet(20, 0); packet[0] = 0x13; packet[1] = 0x4a; packet[2] = 1; packet[5] = 70;
        packet[6] = 0x10; packet[19] = 0x13 + 0x4a + 1 + 70 + 0x10;
        auto result = Decode(c, packet);
        Check(result && result->percentage == 70 && !result->charging, "VGN percentage only");
        ++packet[19]; Check(!Decode(c, packet), "VGN bad checksum");
        packet[5] = 0; packet[19] = 0x13 + 0x4a + 1 + 0x10;
        Check(!Decode(c, packet), "VGN placeholder");
        packet[5] = 101; packet[19] += 101; Check(!Decode(c, packet), "VGN invalid percentage");
        packet.pop_back(); Check(!Decode(c, packet), "VGN truncated input");
        c.path.replace(c.path.find("col01"), 5, "col02");
        Check(Classify(c) == Protocol::None, "unrelated collection");
    }
    auto aula = fixture(0x320f, 0x22a0, "AULA-8K Dongle", R"(\\?\hid#vid_320f&pid_22a0&mi_01#fixture)", true);
    Bytes packet(64, 0); packet[0] = 4; packet[3] = 0x1a; packet[8] = 86; packet[9] = 1;
    auto result = Decode(aula, packet);
    Check(result && result->percentage == 86 && !result->charging, "AULA 8K status");
    packet[9] = 2; Check(!Decode(aula, packet), "AULA invalid flag");
    packet[9] = 0; packet[8] = 101; Check(!Decode(aula, packet), "AULA invalid percentage");
    packet[8] = 0; Check(!Decode(aula, packet), "AULA placeholder");
    packet[8] = 21; packet[4] = 1; Check(!Decode(aula, packet), "AULA header mismatch");
    auto mouse = Mouse(Protocol::None);
    mouse.page = 10; mouse.usage = 0; mouse.vid = 0x1d57; mouse.pid = 0xfa61; mouse.mi = 2;
    mouse.input = 5; mouse.output = 0; mouse.layout.bytes = {{{Report::Input, 3}, 5}};
    Check(Classify(mouse) == Protocol::XentaStatus, "Xenta R1 status channel");
    auto query = BatteryQuery(mouse);
    Check(query.transport == Transport::Passive && query.packet.empty() && query.samples == 2, "R1 link-up sample");
    result = Decode(mouse, {3, 0x10, 0x40, 1, 6});
    Check(result && result->percentage == 60 && result->charging == false && result->estimated, "R1 tenths");
    result = Decode(mouse, {3, 0x10, 0x40, 3, 10});
    Check(result && result->percentage == 100 && result->charging == true, "R1 charging");
    for (const auto& wrong : {Bytes{3, 0x10, 0x40, 1, 0}, Bytes{3, 0x10, 0x40, 1, 11}, Bytes{3, 0x10, 0x40, 2, 5},
        Bytes{3, 0x11, 0x40, 1, 6}, Bytes{3, 0x10, 0x40, 1}, Bytes{3, 0x10, 0x40, 1, 6, 2}})
        Check(!Decode(mouse, wrong), "R1 malformed or unrelated frame");
    mouse.pid = 0xfa60;
    Check(Classify(mouse) == Protocol::DeluxPassive, "shared FA60 route retained");
    const auto legacy = Decode(mouse, {3, 0x10, 0x40, 1, 6});
    Check(legacy && legacy->percentage == 6, "shared FA60 semantics retained");
}
void Tests()
{
    {
        auto bytes = Packet<4>(4, {0xff, 2});
        Check(bytes == Bytes({0xff, 2, 0, 0}) && Prefix(bytes, {0xff, 2}) &&
            !Prefix(bytes, {0xff, 2, 0, 0, 1}), "report prefix and padding");
        Check(Packet<4>(5, {1}).empty() && Packet(1, {1, 2}).empty(), "report bounds");
        Check(ByteSum(bytes, 0, 2) == 257 && Sum8(bytes, 0, 2) == 1 && Xor(bytes, 0, 2) == 253,
            "report sum widths");
        PutU16(bytes, 2, 0x42ab);
        Check(bytes[2] == 0xab && bytes[3] == 0x42 && U16(bytes, 2) == 0x42ab, "little-endian word");
        auto rejects = [](auto operation) {
            try { operation(); } catch (const std::out_of_range&) { return true; }
            return false;
        };
        Check(rejects([&] { U16(bytes, 3); }) && rejects([&] { PutU16(bytes, 3, 1); }) &&
            rejects([&] { PutU16(bytes, 0, 65536); }) && rejects([&] { Xor(bytes, 3, 2); }) &&
            rejects([&] { Sum8(bytes, 0, 5); }), "invalid byte operations must fail closed");
        Check(LowerAscii("VID_0AbC") == "vid_0abc", "case-independent ASCII path tokens");
    }
    AtkNkFf05Tests();
    PassiveReceiverTests();
    IndependentChargeTests();
    StandardReportTests();
    Check(!RequiresInputDrain(Transport::Feature), "feature-only controls never read a nonexistent Input queue");
    Check(!RequiresInputDrain(Transport::Passive) && !RequiresInputDrain(Transport::Standard), "passive and standard transports do not drain input");
    Check(RequiresInputDrain(Transport::Output) && RequiresInputDrain(Transport::ControlOutput) &&
        RequiresInputDrain(Transport::Hidpp), "request/reply Input transports still drain stale packets");
    {
        Candidate mouse; mouse.path="viper-control"; mouse.physical="viper-receiver";
        mouse.vid=0x1532; mouse.pid=0x00e6; mouse.mi=3; mouse.page=0x0c; mouse.usage=1;
        mouse.feature=91; mouse.layout.valid=true; mouse.layout.bytes[{Report::Feature,0}]=90;
        mouse.usbProduct="Razer Viper V4 Pro"; mouse.name="HID-compliant consumer control device";
        Check(Classify(mouse)==Protocol::Razer && mouse.name=="Razer Viper V4 Pro", "Razer model survives the battery profile classification");
        auto identity=CanonicalIdentity(mouse);
        mouse.usbProduct="Razer Viper V4 Pro - White";
        Check(Classify(mouse)==Protocol::Razer && mouse.name==mouse.usbProduct && CanonicalIdentity(mouse)==identity,
            "actual Razer product name is preserved without becoming identity");
        mouse.usbProduct="Razer mouse";
        Check(Classify(mouse)==Protocol::Razer && mouse.name=="Razer Viper V4 Pro", "generic USB product uses precise known model");
        mouse.usbProduct="Razer bad\nname";
        Check(Classify(mouse)==Protocol::Razer && mouse.name=="Razer Viper V4 Pro", "control characters cannot enter Razer display names");
        mouse.pid=0x00e5;mouse.usbProduct.clear();
        Check(Classify(mouse)==Protocol::Razer && mouse.wired, "Viper V4 wired transport stays distinct");
        mouse.pid=0x00cd;mouse.mi=0;mouse.page=1;mouse.usage=2;
        Check(Classify(mouse)==Protocol::Razer && mouse.name=="Razer Basilisk V3 Pro 35K", "old Basilisk receiver is not renamed to V4");
        mouse.pid=0xffff;
        Check(Classify(mouse)==Protocol::None, "Razer product metadata never grants unknown device access");
    }
    {
        Candidate receiver; receiver.path="omni-mi_02&col03"; receiver.physical="omni-container";
        receiver.vid=0x0b05; receiver.pid=0x1ace; receiver.mi=2; receiver.page=0xff01; receiver.usage=1;
        receiver.input=receiver.output=64; receiver.layout.valid=true;
        receiver.layout.bytes[{Report::Input,3}]=64; receiver.layout.bytes[{Report::Output,3}]=64;
        Check(Classify(receiver)==Protocol::None, "OMNI report3 alone cannot invent a paired mouse");
        receiver.pid=0x1ad0;
        Check(Classify(receiver)==Protocol::ExtraMouse && receiver.adapter=="rog_8k", "separate 1AD0 8K adapter retains its existing admission");
    }
    {
        Candidate dock; dock.path="dock-v2-control"; dock.physical="dock-v2-container";
        dock.serial="DOCK12345678901"; dock.vid=0x1532; dock.pid=0x00f1;
        Check(KnownIdentity(dock.vid,dock.pid) && NeedsDescriptor(dock.vid,dock.pid), "Dock V2 Pro remains catalogued");
        dock.mi=3; dock.page=0x0c; dock.usage=1; dock.feature=91;
        dock.layout=ParseDescriptor({0x05,0x0c,0x09,0x01,0xa1,0x01,0x06,0x00,0xff,0x09,0x02,
            0x15,0x00,0x25,0x01,0x75,0x08,0x95,0x5a,0xb1,0x02,0xc0});
        Check(Classify(dock)==Protocol::RazerDock && dock.kind=="unknown", "captured Dock V2 control is a receiver, never a mouse");
        auto wrong=dock;wrong.mi=0;
        Check(Classify(wrong)==Protocol::None, "Dock V2 pointer collection cannot grant control access");
        wrong=dock;wrong.input=1;
        Check(Classify(wrong)==Protocol::None, "Dock V2 requires the captured feature-only geometry");
        wrong=dock;wrong.pid=0x00f2;
        Check(Classify(wrong)==Protocol::None, "Dock V2 does not grant family-wide access");
        const std::string serial="SN1234567890123";
        auto reply = [&](unsigned command, Bytes payload) {
            Bytes b(91,0);b[1]=2;b[2]=0x1f;b[6]=command==0x82?22:command==0xbf?31:2;
            b[7]=command==0x80?7:0;b[8]=static_cast<unsigned char>(command);
            std::copy(payload.begin(),payload.end(),b.begin()+9);
            for(unsigned i=3;i<9+payload.size();++i)b[89]^=b[i];
            // Captured Dock V2 firmware reuses unused bytes for RGB reports.
            if(command!=0xbf)for(unsigned i=9+static_cast<unsigned>(payload.size());i<38;++i)b[i]=static_cast<unsigned char>(0x80+i);
            return b;
        };
        Bytes paired(31,0);paired[0]=2;paired[1]=1;paired[3]=0xe3;paired[5]=paired[6]=0xff;
        auto serialReport=reply(0x82,Bytes(serial.begin(),serial.end()));
        auto power=reply(0x80,{0,0x94});
        Check(RazerDockPayload(serialReport,0x82)->size()==15 && RazerDockPayload(power,0x80)==std::optional<Bytes>(Bytes{0,0x94}),
            "Dock identity and power validate the active-field CRC despite reused RGB padding");
        auto corrupted=power;corrupted[10]^=1;
        Check(!RazerDockPayload(corrupted,0x80), "Dock battery corruption cannot bypass CRC");
        corrupted=serialReport;corrupted[9]^=1;
        Check(!RazerDockPayload(corrupted,0x82), "Dock serial corruption cannot bypass CRC");
        for(unsigned offset : {1u,2u,6u,7u,8u,89u,90u})
        {corrupted=power;corrupted[offset]^=1;Check(!RazerDockPayload(corrupted,0x80), "Dock command, status and CRC correlation");}
        Check(!RazerDockPayload(Bytes(power.begin(),power.end()-1),0x80), "Dock short replies rejected");
        unsigned calls=0,serialCalls=0;
        bool replaceSerial=false,corruptBattery=false,invalidIdentity=false,dualPair=false;
        RazerDockCall call = [&](unsigned transaction,unsigned commandClass,unsigned command,unsigned size) {
            ++calls;
            Check(transaction==0x1f && commandClass==(command==0x80?7u:0u) &&
                size==(command==0x82?22u:command==0xbf?31u:2u), "Dock sends only the captured read commands");
            if(command==0xbf){auto p=paired;if(dualPair){p[4]=1;p[5]=2;p[6]=1;}return reply(command,p);}
            if(command==0x82){++serialCalls;std::string value=invalidIdentity?"000000000000000":replaceSerial&&serialCalls>1?"SN9876543210987":serial;return reply(command,Bytes(value.begin(),value.end()));}
            Check(command==0x80, "Dock never sends an unapproved query");
            auto b=power;if(corruptBattery)b[10]^=1;return b;
        };
        auto found=ReadRazerDockUnits(dock,call);
        Check(found.size()==1 && found[0].first.name=="Razer Basilisk V4 Pro" && found[0].second &&
            found[0].second->percentage==58 && !found[0].second->charging && calls==5,
            "Dock reports the verified paired Basilisk and its exact battery without inferring charging");
        Check(ValidRazerDockUnitIdentity(found[0].first.unit) &&
            found[0].first.identity==CanonicalIdentity(dock)+"|unit="+found[0].first.unit, "Dock child is bound to real unit and exact receiver");
        auto oldIdentity=found[0].first.identity;
        calls=serialCalls=0;
        auto identified=ReadRazerDockUnits(dock,call,false);
        Check(identified.size()==1 && !identified[0].second && calls==4, "Dock identify never requests a battery");
        calls=serialCalls=0;replaceSerial=true;
        Check(ReadRazerDockUnits(dock,call).empty(), "Dock pairing change during a sample cannot inherit old battery");
        replaceSerial=false;invalidIdentity=true;calls=serialCalls=0;
        Check(ReadRazerDockUnits(dock,call).empty() && calls==2, "placeholder serial cannot become a Dock child");
        invalidIdentity=false;dualPair=true;calls=serialCalls=0;
        Check(ReadRazerDockUnits(dock,call).empty() && calls==1, "unverified multi-device routing remains unknown");
        dualPair=false;corruptBattery=true;calls=serialCalls=0;
        auto unavailable=ReadRazerDockUnits(dock,call);
        Check(unavailable.size()==1 && unavailable[0].first.identity==oldIdentity && !unavailable[0].second,
            "invalid battery retains proven identity without inventing a zero reading");
        corruptBattery=false;calls=serialCalls=0;auto stale=dock;stale.unit="pid=00e3;serial=534e39383736353433323130393837";
        Check(ReadRazerDockUnits(stale,call).empty() && calls==2, "read cannot retarget an old configured child after replacement");
        calls=serialCalls=0;auto self=dock;self.serial=serial;
        Check(ReadRazerDockUnits(self,call).empty(), "Dock's own serial is not a downstream mouse identity");
        Check(!ValidRazerDockUnitIdentity("pid=00e3;serial=30303030") &&
            !ValidRazerDockUnitIdentity("pid=00e3;serial=554e4b574e313233") &&
            !ValidRazerDockUnitIdentity("pid=ffff;serial=534e31323334"), "Dock child validation rejects placeholders and unknown models");
    }
    {
        std::set<std::string> journal;
        unsigned events = 0;
        for (unsigned i = 0; i < 4095; ++i) journal.insert("attempt-" + std::to_string(i));
        Check(BeginInitialization(journal, "last", [&] { Check(journal.count("last") == 1, "journal precedes initialized event"); ++events; }), "last journal slot");
        Check(!BeginInitialization(journal, "last", [&] { ++events; }), "existing initialization never retries");
        Check(!BeginInitialization(journal, "overflow", [&] { ++events; }), "full initialization journal refuses a new identity");
        Check(events == 1 && journal.size() == 4096 && !journal.count("overflow"), "full journal emits no unremembered event");
    }
    Bytes descriptor{0x06,0x02,0xff,0x09,2,0xa1,1,0x85,8,0x75,8,0x95,16,0x81,2,0x91,2,0xc0};
    auto layout = ParseDescriptor(descriptor);
    Check(layout.Has(Report::Input,8,17) && layout.Has(Report::Output,8,17), "numbered report geometry");
    descriptor.pop_back(); Check(!ParseDescriptor(descriptor).valid,"unclosed collection");
    Check(!ParseDescriptor({0x76,0xff}).valid,"truncated item");
    Check(!ParseDescriptor({0xb4}).valid,"global stack underflow");
    {
        // Actual Windows descriptors captured from the attached devices on 2026-11-10.
        auto capturedLayout = [](const std::string& hex) {
            Bytes b; for (size_t i = 0; i < hex.size(); i += 2) b.push_back(static_cast<unsigned char>(std::stoul(hex.substr(i, 2), nullptr, 16)));
            return ParseDescriptor(b);
        };
        Candidate logi; logi.path="long-collection";logi.physical="receiver";logi.vid=0x046d;logi.pid=0xc547;
        logi.mi=2;logi.page=0xff00;logi.usage=2;logi.input=logi.output=20;
        logi.layout=capturedLayout("0600ff0902a10185110902150026ff007508951381000902150026ff00750895139100c0");
        Check(Classify(logi)==Protocol::Hidpp,"C547 split long collection supports HID++ queries");
        auto shortOnly=logi;shortOnly.usage=1;shortOnly.input=shortOnly.output=7;shortOnly.layout.bytes.clear();
        shortOnly.layout.bytes[{Report::Input,16}]=7;shortOnly.layout.bytes[{Report::Output,16}]=7;
        Check(Classify(shortOnly)==Protocol::None,"C547 short-only collection cannot receive unit identity");
        auto unrelated=logi;unrelated.pid=0xbeef;
        Check(Classify(unrelated)==Protocol::None,"long geometry does not grant arbitrary receivers");

        Candidate razer;razer.path="battery-collection";razer.physical="headset";razer.vid=0x1532;razer.pid=0x0565;
        razer.mi=3;razer.page=0xff14;razer.usage=1;razer.input=razer.output=64;razer.feature=9;
        razer.layout=capturedLayout("0614ff0901a10185020900150026ff007508953f81020900150026ff007508953f91020900150026ff0075089508b20201c0");
        Check(Classify(razer)==Protocol::HeadsetController&&razer.adapter=="blackshark_v2_hs","BlackShark battery I/O coexists with Feature9");
        razer.layout.bytes.erase({Report::Output,2});
        Check(Classify(razer)==Protocol::None,"BlackShark missing battery output rejected");

        Candidate wireless;wireless.path="azoth-wireless";wireless.physical="wireless-container";
        wireless.vid=0x0b05;wireless.pid=0x1a85;wireless.mi=1;wireless.page=0xff00;wireless.usage=1;
        wireless.input=wireless.output=65;wireless.serial=wireless.uniqueSerial="unique-usb-serial";
        wireless.layout=capturedLayout("0600ff0901a1010902150026ff007508954081020903150026ff00750895409102c0");
        Check(Classify(wireless)==Protocol::ExtraKeyboard,"actual Azoth wireless descriptor");
        auto wired=wireless;wired.pid=0x1a83;wired.path="azoth-wired";wired.physical="wired-container";
        Check(Classify(wired)==Protocol::ExtraKeyboard&&wired.wired,"Azoth wired reuses battery-only protocol");
        Check(CanonicalIdentity(wired)!=CanonicalIdentity(wireless),"Azoth transports retain distinct routable identities");
        Check(SerialScope(wired)==SerialScope(wireless),"proven Azoth bus serial retains catalog cross-PID scope");
        auto unrelatedPid=wireless;unrelatedPid.pid=0x1c25;
        Check(SerialScope(unrelatedPid)!=SerialScope(wireless),"other model with same serial cannot join Azoth scope");
        Check(CanonicalIdentity(wireless).find("|pid=1a85|")!=std::string::npos,"retain historically supported Azoth model PID");
        wireless.hidSerial="unique-usb-serial\x1b";
        auto aliases=LegacyIdentities(wireless);auto old=wireless;old.serial=wireless.hidSerial;
        Check(aliases.size()==1&&aliases[0]==CanonicalIdentity(old)&&aliases[0]!=CanonicalIdentity(wireless),"exact observed raw HID serial supplies legacy key");
        auto unproven=wireless;unproven.serial.clear();
        Check(LegacyIdentities(unproven).empty(),"no legacy alias without authoritative identity");
        unproven=wireless;unproven.hidSerial=unproven.serial;
        Check(LegacyIdentities(unproven).empty(),"do not emit canonical identity as its own alias");
        std::vector<Candidate> pair{wireless,wired};SelectUnique(pair);
        Check(pair[0].protocol==Protocol::ExtraKeyboard&&pair[1].protocol==Protocol::ExtraKeyboard&&pair[0].identity!=pair[1].identity,
            "proven Azoth pair keeps both transport endpoints");
        auto wiredAliases=LegacyIdentities(pair[1]);
        Check(wiredAliases.size()==2&&std::find(wiredAliases.begin(),wiredAliases.end(),aliases[0])!=wiredAliases.end()&&
            std::find(wiredAliases.begin(),wiredAliases.end(),CanonicalIdentity(wireless))!=wiredAliases.end(),
            "wired endpoint retains old normalized key and exact proven receiver alias");
        Check(LegacyIdentities(pair[0])==aliases,"receiver remains available with its exact legacy alias");
        auto extraReceiver=wireless;extraReceiver.path="second-azoth-receiver";extraReceiver.physical="second-receiver-container";
        pair={wireless,extraReceiver,wired};SelectUnique(pair);
        Check(pair[2].confirmedLegacyIdentities.empty(),"multiple matching receivers never transfer an unconfirmed raw HID alias");
        wired.serial=wired.uniqueSerial="other-usb-serial";pair={wireless,wired};SelectUnique(pair);
        Check(pair[0].protocol==Protocol::ExtraKeyboard&&pair[1].protocol==Protocol::ExtraKeyboard&&pair[0].identity!=pair[1].identity,"different Azoth units never merge");
        auto separateAliases=LegacyIdentities(pair[1]);
        Check(separateAliases.size()==1&&std::find(separateAliases.begin(),separateAliases.end(),aliases[0])==separateAliases.end(),
            "different serial retains only its own historic key, never another receiver alias");
        auto unverified=wireless;unverified.uniqueSerial.clear();
        Check(LegacyIdentities(unverified).empty(),"legacy aliases require a bus-validated unique serial");
        wired.serial.clear();wireless.serial.clear();pair={wireless,wired};SelectUnique(pair);
        Check(pair[0].protocol==Protocol::ExtraKeyboard&&pair[1].protocol==Protocol::ExtraKeyboard&&pair[0].identity!=pair[1].identity,"missing serial does not prove Azoth pair");
    }
    auto c = Mouse(Protocol::Compx);
    Check(Classify(c) == Protocol::Compx,"finite COMPX match");
    auto privateMouse = c; privateMouse.pid = 0xf517;
    Check(Classify(privateMouse) == Protocol::ExtraMouse && privateMouse.adapter == "x23_compx", "shared X23 receiver requires model proof");
    auto privateKeyboard = c; privateKeyboard.vid = 0x3151; privateKeyboard.pid = 0x5026; privateKeyboard.mi = 2;
    privateKeyboard.page = 0xffff; privateKeyboard.usage = 2; privateKeyboard.input = privateKeyboard.output = 0; privateKeyboard.feature = 65;
    privateKeyboard.layout.bytes.clear(); privateKeyboard.layout.bytes[{Report::Feature,0}] = 64;
    privateKeyboard.keyboard = true;
    Check(Classify(privateKeyboard) == Protocol::KeyboardAdvanced && privateKeyboard.adapter == "keycool_k19", "physical keyboard presence does not reject a vendor collection");
    auto unknown = c; unknown.pid = 0xbeef;
    auto t7 = c; t7.vid=0x36f9;t7.pid=0xf008;t7.mi=0;t7.page=0xff90;t7.usage=1;t7.input=t7.output=64;
    t7.layout.bytes.clear();t7.layout.bytes[{Report::Input,0x55}]=64;t7.layout.bytes[{Report::Output,0x55}]=64;
    Check(Classify(t7)==Protocol::Xiberia,"T7 requires defined input/output55");
    t7.layout.bytes.erase({Report::Output,0x55});Check(Classify(t7)==Protocol::None,"T7 cannot use input-only collection");
    auto mg68=c;mg68.vid=0x3151;mg68.pid=0x5038;mg68.mi=2;mg68.page=0xffff;mg68.usage=2;mg68.feature=65;
    mg68.layout.bytes.clear();mg68.layout.bytes[{Report::Feature,0}]=64;
    Check(Classify(mg68)==Protocol::Irok,"MG68 explicit unnumbered feature");
    Bytes status(65);status[2]=67;auto mg68Reading=Decode(mg68,status);
    Check(mg68Reading&&mg68Reading->percentage==67&&!Decode(mg68,BatteryQuery(mg68).packet),"MG68 percent and echo rejection");
    Check(Classify(unknown) == Protocol::None,"no family-wide PID grants");
    auto wrong = c; wrong.layout.bytes[{Report::Output,8}] = 18;
    Check(Classify(wrong) == Protocol::None,"report capability gate");
    std::vector<Candidate> duplicates{c,c}; duplicates[1].path = "second-channel";
    SelectUnique(duplicates);
    Check(duplicates[0].protocol == Protocol::None && duplicates[1].protocol == Protocol::None,"ambiguous channel rejected");
    {
        auto other=c;other.physical="other-device-container";other.path="other-device-channel";
        auto first=c;first.serial=other.serial="reused-hid-serial";
        std::vector<Candidate> endpoints{first,other};SelectUnique(endpoints);
        Check(endpoints[0].protocol==Protocol::Compx&&endpoints[1].protocol==Protocol::Compx&&endpoints[0].identity!=endpoints[1].identity,
            "serial identity collision never disables independent verified query endpoints");
        Check(endpoints[0].serial==first.serial&&endpoints[1].serial==other.serial,"routing fallback preserves revalidation serial metadata");
        auto third=first;third.pid=0x1234;
        Check(SerialScope(first)!=SerialScope(third),"equal serial strings on unrelated PIDs have different scopes");
        // Identity fallback must retain the parent-prefix HID++ child contract.
        first.protocol=other.protocol=Protocol::Hidpp;
        endpoints={first,other};SelectUnique(endpoints);
        auto child=endpoints[0];child.unit="01020304|model=408200000000";
        Check(CanonicalIdentity(child)==endpoints[0].identity+"|unit="+child.unit,"endpoint identity suffix precedes HID++ unit suffix");
        std::vector<Candidate> ambiguous{c,c};ambiguous[1].path="second-same-physical-channel";
        ambiguous[1].serial="different-hid-serial";SelectUnique(ambiguous);
        Check(ambiguous[0].protocol==Protocol::None&&ambiguous[1].protocol==Protocol::None,
            "different serial metadata never bypasses ambiguous protocol-channel rejection");
    }
    auto copy = c; copy.mi = 2;
    Check(CanonicalIdentity(c) != CanonicalIdentity(copy),"interface identity");
    copy = c; copy.physical = "other-container";
    Check(CanonicalIdentity(c) != CanonicalIdentity(copy),"receiver identity");
    c.serial="unique-device-serial";copy=c;copy.path="different-port-collection";copy.physical="different-port-container";
    Check(CanonicalIdentity(c)==CanonicalIdentity(copy),"serial identity survives port changes");c.serial.clear();
    auto query = BatteryQuery(c);
    Check(query.packet.size() == 17 && query.packet[16] == 0x49,"COMPX immutable query");
    Check(!Decode(c,query.packet),"COMPX echo rejected");
    Bytes b(17); b[0]=8; b[1]=4; b[2]=1; b[6]=67; b[7]=1;
    b[16] = static_cast<unsigned char>(0x55-8-4-1-67-1);
    auto r=Decode(c,b); Check(r && r->percentage==67 && r->charging==true,"COMPX battery checksum");
    b[6]=101; Check(!Decode(c,b),"invalid percentage/checksum");
    c.protocol=Protocol::Nordic; b.assign(64,0); b[0]=8;b[1]=0x72;b[5]=7;b[6]=1;b[7]=0;
    r=Decode(c,b); Check(r && r->percentage==0 && !r->charging,"zero is distinct from missing, charging unknown");
    b[2]=1;r=Decode(c,b);Check(r && !r->percentage && r->state=="sleeping","Nordic sleep");
    c.protocol=Protocol::Sonix;b.assign(65,0);b[1]=1;b[2]=8;b[3]=0x81;b[4]=1;b[7]=75;
    r=Decode(c,b);Check(r && r->percentage==75,"Sonix register correlation");
    Check(!Decode(c,b,1),"Sonix wrong register rejected");
    c.protocol=Protocol::Incott;b.assign(8,0);b[0]=9;b[1]=0x80|40;
    r=Decode(c,b);Check(r && r->percentage==40 && r->charging==true,"passive charging bit");
    Check(BatteryQuery(c).packet.empty(),"passive sends no packet");
    c.protocol=Protocol::Steelseries;b={0xd2,0x80|11};r=Decode(c,b);
    Check(r && r->percentage==50 && r->estimated && r->charging==true,"Aerox bands stay estimated");
    c.protocol=Protocol::Blackshark;Check(OnceOnly(c.protocol),"once-only classification");
    b.assign(64,0);b[0]=2;b[10]=0x21;b[11]=2;b[12]=1;b[13]=0;
    r=Decode(c,b);Check(r && r->percentage==0,"BlackShark fresh zero");
    b[12]=2;Check(!Decode(c,b),"BlackShark payload framing");
    c.protocol=Protocol::Razer;c.transaction=0x1f;
    b.assign(91,0);b[1]=2;b[2]=0x1f;b[6]=2;b[7]=7;b[8]=0x80;b[10]=128;
    for(unsigned i=3;i<89;++i)b[89]^=b[i];
    r=Decode(c,b);Check(r && r->percentage==50 && !r->charging,"Razer transaction checksum");
    b[2]=0xff;Check(!Decode(c,b),"Razer wrong transaction");
    r=DecodeHidppBattery(0x1001,{0x0e,0xe3,0});
    Check(r && r->estimated && r->percentage==50,"HID++ voltage estimate");
    r=DecodeHidppBattery(0x1004,{0,0,0,0},true);
    Check(r&&r->percentage==0,"HID++ precise true zero supported");
    r=DecodeHidppBattery(0x1004,{0,2,0,0},false);
    Check(r&&!r->percentage&&r->levelText=="low","HID++ bands retain original meaning");
    r=DecodeHidppBattery(0x1000,{0,0,0});
    Check(r&&!r->percentage,"HID++ 1000 reserved zero is unknown");
    r=DecodeHidppBattery(0x1004,{50,0,4,0});
    Check(r&&!r->charging,"HID++ charging error is unknown, never charging");
    Bytes unitInfo{2,1,2,3,4,0,4,0x40,0x82,0,0,0,0};
    auto unit=HidppUnitIdentity(unitInfo);Check(unit=="01020304|model=408200000000","HID++ hardware unit identity");
    Check(!ValidHidppUnitIdentity("00000000|model=408200000000"),"HID++ placeholder unit blocked");
    c.protocol=Protocol::Hidpp;c.unit=unit;copy=c;copy.unit="05060708|model=408200000000";
    Check(CanonicalIdentity(c)!=CanonicalIdentity(copy),"paired replacement gets distinct stable identity");c.unit.clear();
    // Replay multiple paired devices, slot changes, duplicate IDs and pairing races
    // through the actual routing engine. The injected transport never opens hardware.
    Candidate receiver=c;receiver.unit.clear();receiver.identity=CanonicalIdentity(receiver);
    std::map<unsigned,unsigned> peers{{1,0x11},{2,0x22}};
    std::map<unsigned,unsigned> infoCalls;bool changePairing=false;
    HidppCall fake=[&](unsigned slot,unsigned feature,unsigned function,Bytes params)->Bytes{
        if(!peers.count(slot))return {};
        if(feature==0&&function==1)return {2,0,params[2]};
        if(feature==0&&function==0)
        {
            unsigned id=(unsigned(params[0])<<8)|params[1];
            return {static_cast<unsigned char>(id==3?1:id==5?2:id==0x1004?3:0),0,0};
        }
        if(feature==2&&function==2)return {static_cast<unsigned char>(slot==1?3:0)};
        if(feature==1&&function==0)
        {
            Bytes body{2,1,2,3,static_cast<unsigned char>(peers[slot]),0,4,0x40,0x82,0,0,0,0};
            if(changePairing&&++infoCalls[slot]>=3)body[4]^=0x80;
            return body;
        }
        if(feature==3&&function==0)return {15,2};
        if(feature==3&&function==1)return {static_cast<unsigned char>(peers[slot]),0,0,0};
        return {};
    };
    unsigned batteryQueries=0;
    HidppCall identifyOnly=[&](unsigned slot,unsigned feature,unsigned function,Bytes params)->Bytes{
        if(feature==3||(feature==0&&function==0&&params.size()>=2&&params[0]==0x10))++batteryQueries;
        return fake(slot,feature,function,std::move(params));
    };
    auto identified=ReadHidppUnits(receiver,identifyOnly,false);
    Check(identified.size()==2&&batteryQueries==0&&!identified[0].second&&!identified[1].second,"HID++ identify never queries any battery feature");
    auto units=ReadHidppUnits(receiver,fake);
    Check(units.size()==2&&units[0].first.identity!=units[1].first.identity,"HID++ multi-slot units are independent");
    std::string firstIdentity=units[0].first.identity;
    std::swap(peers[1],peers[2]);units=ReadHidppUnits(receiver,fake);
    Check(units.size()==2&&units[1].first.identity==firstIdentity,"HID++ slot reassignment preserves unit identity");
    Candidate selected=units[1].first;units=ReadHidppUnits(selected,fake);
    Check(units.size()==1&&units[0].first.identity==firstIdentity,"HID++ resolves only requested hardware unit");
    peers[1]=0x33;peers[2]=0x44;Check(ReadHidppUnits(selected,fake).empty(),"paired replacement cannot inherit old selection");
    peers[1]=peers[2]=0x55;Check(ReadHidppUnits(receiver,fake).empty(),"duplicate hardware unit identities are blocked");
    peers={{1,0x11}};changePairing=true;infoCalls.clear();units=ReadHidppUnits(receiver,fake);
    Check(units.size()==1&&!units[0].second,"HID++ pairing change invalidates battery reply");
    {
        changePairing=false;infoCalls.clear();
        const std::string modelName="G502 X LIGHTSPEED";
        unsigned nameCalls=0;bool failedChunk=false,failedNameCheck=false,oversized=false;
        HidppCall named=[&](unsigned slot,unsigned feature,unsigned function,Bytes params)->Bytes{
            if(feature==2&&function==0){++nameCalls;return {static_cast<unsigned char>(oversized?65:modelName.size())};}
            if(feature==2&&function==1)
            {
                ++nameCalls;if(failedChunk)return {};
                size_t offset=params[0],end=std::min(modelName.size(),offset+16);
                return Bytes(modelName.begin()+offset,modelName.begin()+end);
            }
            if(failedNameCheck&&nameCalls&&feature==1&&function==0)return {};
            return fake(slot,feature,function,std::move(params));
        };
        std::map<std::string,std::string> names;
        auto namedUnits=ReadHidppUnits(receiver,named,true,&names);
        Check(namedUnits.size()==1&&namedUnits[0].first.name==modelName&&namedUnits[0].first.kind=="mouse"&&namedUnits[0].second&&namedUnits[0].second->percentage==0x11,"HID++ count/chunks supply real name without changing battery/type");
        Check(nameCalls==3&&names.size()==1,"HID++ name offsets advance across long report chunks");
        auto namedIdentity=namedUnits[0].first.identity;
        namedUnits=ReadHidppUnits(receiver,named,true,&names);
        Check(nameCalls==3&&namedUnits[0].first.identity==namedIdentity&&namedUnits[0].first.name==modelName,"confirmed unit/model name cache avoids repeated queries");
        names.clear();nameCalls=0;failedChunk=true;
        namedUnits=ReadHidppUnits(receiver,named,true,&names);
        Check(names.empty()&&namedUnits[0].second&&namedUnits[0].first.name=="Logitech HID++ mouse","optional name timeout preserves fresh battery and generic fallback");
        failedChunk=false;failedNameCheck=true;nameCalls=0;
        namedUnits=ReadHidppUnits(receiver,named,true,&names);
        Check(names.empty()&&namedUnits[0].second,"optional name identity recheck failure cannot discard confirmed battery");
        failedNameCheck=false;oversized=true;nameCalls=0;
        namedUnits=ReadHidppUnits(receiver,named,true,&names);
        Check(nameCalls==1&&names.empty()&&namedUnits[0].second,"oversized name count never causes unbounded metadata queries");
    }
    Check(HidppReplyMatches({0x10,1,4,0x19,90,0,0},1,4,0x19),"HID++ address correlation");
    Check(!HidppReplyMatches({0x10,1,4,0x18,90,0,0},1,4,0x19),"HID++ stale tag rejected");
    c.protocol=Protocol::Gaia;r=Decode(c,{0xff,1,0,1,0x2e,0x50,0x23,6,42});
    Check(r&&r->percentage==42,"GAIA complete frame");
    Check(!Decode(c,{0xff,1,0,2,0x2e,0x50,0x23,6,42}),"GAIA length rejects truncation");
    c.protocol=Protocol::N9Serial;b.assign(64,0);b[0]=4;b[2]=3;b[4]=0x80|61;
    r=Decode(c,b);Check(r&&r->percentage==61&&r->charging==true,"N9 serial status");
    c.protocol=Protocol::OHub;Check(!Decode(c,{0x87,0}),"O HUB missing is not zero");
    r=Decode(c,{0x87,80});Check(r&&r->percentage==80&&!r->charging,"O HUB percent only");
    Check(SonyRequest(3,2).empty(),"Sony refuses non-GET command");
    b={4,0xff,11,0,0x96,0xc3,0x14,4,0x10,0x34,0x12,1,70,0};
    for(size_t i=3;i+1<b.size();++i)b.back()=static_cast<unsigned char>(b.back()+b[i]);
    auto payload=SonyPayload(b,4,0x1234);Check(payload&&*payload==Bytes({1,70}),"Sony correlated checksum");
    Check(!SonyPayload(b,4,0x1235),"Sony stale transaction");
    c.protocol=Protocol::F87Passive;b.assign(20,0);b[0]=0x13;b[1]=0xa;b[2]=1;b[4]=4;b[5]=5;b[6]=72;
    for(unsigned i=0;i<19;++i)b[19]=static_cast<unsigned char>(b[19]+b[i]);
    r=Decode(c,b);Check(r&&r->percentage==72&&!r->charging,"FA09 battery event checksum");
    b[5]=2;Check(!Decode(c,b),"FA09 connection event is not battery");
    {
        auto board = Mouse(Protocol::None);
        board.pointer = false; board.keyboard = true; board.vid = 0x258a; board.pid = 0x01bb;
        board.input = board.output = 20; board.layout.bytes = {{{Report::Input, 0x13}, 20}};
        Check(Classify(board) == Protocol::IlovbeeStatus && board.kind == "keyboard", "B98 collection");
        const auto b98 = BatteryQuery(board);
        Check(b98.packet.empty() && b98.transport == Transport::Passive && b98.samples == 1, "B98 input only");
        Bytes event(20, 0);
        auto buildEvent = [&](unsigned type, unsigned level, unsigned flags)
        {
            event[0] = 0x13; event[1] = 10; event[2] = 1; event[4] = 4;
            event[5] = static_cast<unsigned char>(type); event[6] = static_cast<unsigned char>(level);
            event[7] = static_cast<unsigned char>(flags); event[19] = 0;
            for (unsigned i = 0; i < 19; ++i) event[19] = static_cast<unsigned char>(event[19] + event[i]);
            return Decode(board, event);
        };
        auto v = buildEvent(5, 0, 0);
        Check(v && v->percentage == 0 && !v->charging, "B98 true zero");
        Check(!buildEvent(2, 0, 0) && !buildEvent(2, 1, 0), "B98 power events are not levels");
        Check(!buildEvent(5, 100, 1) && !buildEvent(5, 101, 0), "B98 charger edge or out of range");
        v = buildEvent(5, 77, 0);
        Check(v && v->percentage == 77, "B98 status");
        event[19] ^= 1; Check(!Decode(board, event), "B98 checksum");
        board.feature = 8;
        Check(Classify(board) == Protocol::None, "shared 01BB with another descriptor");
        board.vid = 0x1a2c; board.pid = 0x8fff; board.mi = 0; board.feature = 0;
        board.input = board.output = 65; board.layout.bytes = {{{Report::Input, 0}, 64}};
        Check(Classify(board) == Protocol::LangtuStatus && board.kind == "keyboard", "T98 channel");
        const auto t98 = BatteryQuery(board);
        Check(t98.packet.empty() && t98.transport == Transport::Passive && t98.samples == 1 &&
            t98.waitMs >= 5500 && t98.waitMs < 7000, "T98 one passive heartbeat");
        Bytes frame {0xaa,0x55,0xcc,0x33,0x0e,73,1}; frame.resize(64);
        v = Decode(board, frame);
        Check(v && v->percentage == 73 && !v->charging, "T98 status");
        frame.insert(frame.begin(), 0); v = Decode(board, frame);
        Check(v && v->percentage == 73, "T98 native leading zero");
        frame[6] = 255; Check(!Decode(board, frame), "T98 transition sentinel");
        frame[6] = 84; frame[5] = 9; Check(!Decode(board, frame), "T98 foreign command");
        board.mi = 3; board.page = board.usage = 0xff01; board.input = 4;
        Check(Classify(board) == Protocol::None, "T98 silent notification collection");
    }
    // Every decoder rejects every truncated packet; random bytes never escape bounds.
    for(auto protocol : {Protocol::Compx,Protocol::Nordic,Protocol::Razer,Protocol::Rog,Protocol::RogStandard,
        Protocol::Mhub,Protocol::MhubV2,Protocol::Sonix,Protocol::Incott,Protocol::Rapoo,Protocol::X23,
        Protocol::X23Passive,Protocol::Steelseries,Protocol::Blackshark,Protocol::Xiberia,Protocol::N9Serial,
        Protocol::OHub,Protocol::Gaia,Protocol::IlovbeeStatus,Protocol::LangtuStatus,Protocol::F87Passive,Protocol::DeluxPassive,Protocol::Rainy75,Protocol::Irok,Protocol::Langtu,Protocol::Pelta})
    {
        c.protocol=protocol;
        for(unsigned size=0;size<=130;++size)
        {
            Bytes invalid(size,0xff);Check(!Decode(c,invalid),"malformed/truncated decoder frame");
        }
    }
}
}
int RunPeripheralSelfTests()
{
    try { Tests(); peripheral::extra_keyboard::OfflineSelfTests(); peripheral::keyboard_advanced::OfflineSelfTests(); peripheral::headset_controller::OfflineSelfTests(); peripheral::extra_mouse::OfflineSelfTests(); std::cout << "Peripheral probe offline selftests passed\n"; return 0; }
    catch(const std::exception& e) { std::cerr << "Peripheral probe selftest failed: " << e.what() << '\n'; return 1; }
}
