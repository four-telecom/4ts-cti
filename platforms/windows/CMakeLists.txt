# Native Windows components of 4TS CTI für Vodia.
#   cmake -S platforms/windows -B build/win-x64 -G "Visual Studio 17 2022" -A x64
#   cmake --build build/win-x64 --config Release
#   ctest --test-dir build/win-x64 -C Release
# Requires: Visual Studio 2022 (Desktop C++ workload) with a Windows 10/11 SDK (tapi.h, tspi.h, tapi32.lib).
cmake_minimum_required(VERSION 3.21)
project(VodiaUniversalCtiNative VERSION 0.1.0 LANGUAGES CXX)

if(NOT WIN32)
  message(FATAL_ERROR "The TAPI service provider can only be built for Windows.")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>") # static CRT: no VC++ redist inside svchost

add_compile_definitions(UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00)
# Spectre-mitigated CRT libraries are a separate VS component
# (Microsoft.VisualStudio.Component.VC.Runtimes.x86.x64.Spectre). Enable for release builds.
option(VODIA_ENABLE_SPECTRE "Compile with /Qspectre (requires Spectre-mitigated libraries)" OFF)
if(MSVC)
  add_compile_options(/W4 /WX /permissive- /EHsc /guard:cf /sdl)
  if(VODIA_ENABLE_SPECTRE)
    add_compile_options(/Qspectre)
  endif()
  add_link_options(/guard:cf /DYNAMICBASE /NXCOMPAT)
endif()

# ---- TSP DLL (installed as %SystemRoot%\System32\vodiacti.tsp) ----
add_library(vodiacti SHARED
  tapi-tsp/src/tsp.cpp
  tapi-tsp/src/ipc_client.cpp
  tapi-tsp/src/vodiacti.def
  tapi-tsp/src/vodiacti.rc)
target_include_directories(vodiacti PRIVATE tapi-tsp/src)
target_link_libraries(vodiacti PRIVATE advapi32 shell32)
set_target_properties(vodiacti PROPERTIES OUTPUT_NAME "vodiacti" SUFFIX ".tsp" PREFIX "")

# ---- TAPI 2.x test application ----
add_executable(tapitest ../../tests/windows-tapi/tapitest.cpp)
target_link_libraries(tapitest PRIVATE tapi32)

# ---- portable unit test for the VCTI/1 codec (shared with the .NET implementation) ----
enable_testing()
add_executable(vcti_codec_test ../../tests/windows-tapi/vcti_codec_test.cpp)
target_include_directories(vcti_codec_test PRIVATE tapi-tsp/src)
add_test(NAME vcti_codec_test COMMAND vcti_codec_test)

install(TARGETS vodiacti RUNTIME DESTINATION bin)
install(TARGETS tapitest RUNTIME DESTINATION bin)
