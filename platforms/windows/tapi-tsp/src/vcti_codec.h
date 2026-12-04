// VCTI/1 line codec (see core/Vodia.Cti.Core/Ipc/VctiProtocol.cs – both sides must stay identical).
// Fields are TAB separated, one message per LF-terminated line, UTF-8.
// '%', TAB, CR, LF inside a field are encoded as %25 %09 %0D %0A.
#pragma once

#include <string>
#include <vector>

namespace vcti {

inline std::string EncodeField(const std::string& in)
{
    std::string out;
    out.reserve(in.size());
    for (char c : in) {
        switch (c) {
        case '%': out += "%25"; break;
        case '\t': out += "%09"; break;
        case '\r': out += "%0D"; break;
        case '\n': out += "%0A"; break;
        default: out += c; break;
        }
    }
    return out;
}

inline std::string Encode(const std::vector<std::string>& fields)
{
    std::string line;
    for (size_t i = 0; i < fields.size(); ++i) {
        if (i) line += '\t';
        line += EncodeField(fields[i]);
    }
    return line;
}

inline std::string DecodeField(const std::string& in)
{
    std::string out;
    out.reserve(in.size());
    for (size_t i = 0; i < in.size(); ++i) {
        if (in[i] == '%' && i + 2 < in.size()) {
            const char a = in[i + 1];
            const char b = static_cast<char>(in[i + 2] >= 'a' && in[i + 2] <= 'z' ? in[i + 2] - 32 : in[i + 2]);
            char decoded = 0;
            if (a == '2' && b == '5') decoded = '%';
            else if (a == '0' && b == '9') decoded = '\t';
            else if (a == '0' && b == 'D') decoded = '\r';
            else if (a == '0' && b == 'A') decoded = '\n';
            if (decoded) {
                out += decoded;
                i += 2;
                continue;
            }
        }
        out += in[i];
    }
    return out;
}

inline std::vector<std::string> Decode(std::string line)
{
    if (!line.empty() && line.back() == '\r') line.pop_back();
    std::vector<std::string> fields;
    size_t start = 0;
    for (;;) {
        const size_t tab = line.find('\t', start);
        fields.push_back(DecodeField(line.substr(start, tab == std::string::npos ? std::string::npos : tab - start)));
        if (tab == std::string::npos) break;
        start = tab + 1;
    }
    return fields;
}

} // namespace vcti
