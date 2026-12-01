cmake_minimum_required(VERSION 3.22)
project(pae_win LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded")

# Locate .NET nethost native directory (headers + libnethost.lib)
if(NOT DEFINED PAE_NETHOST_DIR OR "${PAE_NETHOST_DIR}" STREQUAL "")
    file(GLOB _PAE_HOST_CANDIDATES
        "$ENV{ProgramFiles}/dotnet/packs/Microsoft.NETCore.App.Host.win-x64/*/runtimes/win-x64/native"
        "C:/Program Files/dotnet/packs/Microsoft.NETCore.App.Host.win-x64/*/runtimes/win-x64/native")
    list(SORT _PAE_HOST_CANDIDATES COMPARE NATURAL ORDER DESCENDING)
    foreach(_cand IN LISTS _PAE_HOST_CANDIDATES)
        if(EXISTS "${_cand}/libnethost.lib" AND EXISTS "${_cand}/nethost.h")
            set(PAE_NETHOST_DIR "${_cand}")
            break()
        endif()
    endforeach()
endif()

if(NOT EXISTS "${PAE_NETHOST_DIR}/libnethost.lib" OR NOT EXISTS "${PAE_NETHOST_DIR}/nethost.h")
    message(FATAL_ERROR "Could not locate Microsoft.NETCore.App.Host.win-x64 native pack (set -DPAE_NETHOST_DIR=...).")
endif()

set(MINHOOK_DIR "${CMAKE_CURRENT_SOURCE_DIR}/third_party/minhook")
if(NOT EXISTS "${MINHOOK_DIR}/include/MinHook.h")
    message(FATAL_ERROR "MinHook sources missing at ${MINHOOK_DIR}.")
endif()

add_library(minhook STATIC
    "${MINHOOK_DIR}/src/buffer.c"
    "${MINHOOK_DIR}/src/hook.c"
    "${MINHOOK_DIR}/src/trampoline.c"
    "${MINHOOK_DIR}/src/hde/hde64.c"
)
target_include_directories(minhook PUBLIC "${MINHOOK_DIR}/include")
target_compile_options(minhook PRIVATE /W3)

add_library(version SHARED
    src/pae_win_bridge.h
    src/version.def
    src/version_proxy.cpp
    src/pae_win_bootstrap.cpp
)

set_target_properties(version PROPERTIES
    OUTPUT_NAME "version"
    PREFIX ""
    SUFFIX ".dll"
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_CURRENT_BINARY_DIR}"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_CURRENT_BINARY_DIR}"
)

target_include_directories(version PRIVATE
    src
    "${PAE_NETHOST_DIR}"
)

target_compile_definitions(version PRIVATE
    UNICODE
    _UNICODE
    NETHOST_USE_AS_STATIC
    NOMINMAX
)

target_compile_options(version PRIVATE /W4 /WX- /EHsc)
target_link_libraries(version PRIVATE
    minhook
    "${PAE_NETHOST_DIR}/libnethost.lib"
)
