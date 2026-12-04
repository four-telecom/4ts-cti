// Mirrors VctiProtocolTests in the .NET test suite to keep both codec implementations identical.
#include "vcti_codec.h"

#include <cstdio>

static int failures = 0;
#define CHECK(cond)                                                       \
    do {                                                                  \
        if (!(cond)) {                                                    \
            std::printf("FAILED: %s (line %d)\n", #cond, __LINE__);       \
            ++failures;                                                   \
        }                                                                 \
    } while (0)

int main()
{
    const std::vector<std::string> fields{"EVT", "CALL", "a\tb", "100%", "line1\nline2\r", "", "M\xC3\xBCller"};
    const std::string line = vcti::Encode(fields);
    CHECK(line.find('\n') == std::string::npos);
    CHECK(vcti::Decode(line) == fields);

    const auto kept = vcti::Decode("%41\t%");
    CHECK(kept.size() == 2 && kept[0] == "%41" && kept[1] == "%");

    const auto crlf = vcti::Decode("RES\t1\tOK\r");
    CHECK(crlf.size() == 3 && crlf[2] == "OK");

    // Byte-exact compatibility with the .NET encoder for a CALL event.
    CHECK(vcti::Encode({"EVT", "CALL", "0", "c000001", "IN", "OFFERING", "NONE", "+43111", "Alice", "3"}) ==
          "EVT\tCALL\t0\tc000001\tIN\tOFFERING\tNONE\t+43111\tAlice\t3");

    std::printf(failures ? "vcti_codec_test: %d failure(s)\n" : "vcti_codec_test: all passed\n", failures);
    return failures ? 1 : 0;
}
