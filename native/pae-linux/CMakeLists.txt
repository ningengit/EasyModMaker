cmake_minimum_required(VERSION 3.22)
project(pae_linux LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

# Locate .NET nethost native directory (headers + libnethost.a)
if(NOT DEFINED DOTNET_HOST_DIR OR "${DOTNET_HOST_DIR}" STREQUAL "")
    if(DEFINED ENV{DOTNET_HOST_DIR} AND NOT "$ENV{DOTNET_HOST_DIR}" STREQUAL "")
        set(DOTNET_HOST_DIR "$ENV{DOTNET_HOST_DIR}")
    else()
        file(GLOB _PAE_HOST_CANDIDATES
            "/usr/share/dotnet/packs/Microsoft.NETCore.App.Host.linux-x64/*/runtimes/linux-x64/native"
            "/usr/lib/dotnet/packs/Microsoft.NETCore.App.Host.linux-x64/*/runtimes/linux-x64/native"
            "$ENV{HOME}/.dotnet/packs/Microsoft.NETCore.App.Host.linux-x64/*/runtimes/linux-x64/native"
            "$ENV{HOME}/.nuget/packages/microsoft.netcore.app.host.linux-x64/*/runtimes/linux-x64/native")
        list(SORT _PAE_HOST_CANDIDATES COMPARE NATURAL ORDER DESCENDING)
        foreach(_cand IN LISTS _PAE_HOST_CANDIDATES)
            if(EXISTS "${_cand}/libnethost.a" AND EXISTS "${_cand}/nethost.h")
                set(DOTNET_HOST_DIR "${_cand}")
                break()
            endif()
        endforeach()
    endif()
endif()

if(NOT EXISTS "${DOTNET_HOST_DIR}/libnethost.a" OR NOT EXISTS "${DOTNET_HOST_DIR}/nethost.h")
    message(FATAL_ERROR
        "Could not locate Microsoft.NETCore.App.Host.linux-x64 native pack (libnethost.a + nethost.h). "
        "Install .NET 11 SDK / host pack or pass -DDOTNET_HOST_DIR=/path/to/runtimes/linux-x64/native.")
endif()

# Permissive native hooking dependency: SafetyHook (BSL-1.0) + Zydis (MIT)
set(SAFETYHOOK_FETCH_ZYDIS ON CACHE BOOL "" FORCE)
if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/third_party/safetyhook/CMakeLists.txt")
    add_subdirectory("${CMAKE_CURRENT_SOURCE_DIR}/third_party/safetyhook" safetyhook_build EXCLUDE_FROM_ALL)
else()
    include(FetchContent)
    FetchContent_Declare(
        safetyhook
        GIT_REPOSITORY https://github.com/cursey/safetyhook.git
        GIT_TAG v0.6.4
    )
    FetchContent_MakeAvailable(safetyhook)
endif()

add_library(pae_linux SHARED
    src/pae_linux_bridge.h
    src/pae_linux_bootstrap.cpp
)

set_target_properties(pae_linux PROPERTIES
    OUTPUT_NAME "pae_linux"
    PREFIX "lib"
    SUFFIX ".so"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}"
)

target_include_directories(pae_linux PRIVATE
    src
    "${DOTNET_HOST_DIR}"
)

target_link_libraries(pae_linux PRIVATE
    safetyhook
    "${DOTNET_HOST_DIR}/libnethost.a"
    dl
    pthread
)
