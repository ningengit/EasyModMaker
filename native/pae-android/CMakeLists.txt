cmake_minimum_required(VERSION 3.22)
project(pae_android LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(SHADOWHOOK_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/third_party/shadowhook")
set(SHADOWHOOK_LIB "${SHADOWHOOK_ROOT}/lib/${ANDROID_ABI}/libshadowhook.so")
if(NOT EXISTS "${SHADOWHOOK_LIB}")
    message(FATAL_ERROR "Missing libshadowhook.so at ${SHADOWHOOK_LIB}")
endif()

add_library(shadowhook SHARED IMPORTED)
set_target_properties(shadowhook PROPERTIES
    IMPORTED_LOCATION "${SHADOWHOOK_LIB}"
    INTERFACE_INCLUDE_DIRECTORIES "${SHADOWHOOK_ROOT}/include"
)

add_link_options("-Wl,-z,max-page-size=16384")

add_library(pae_native SHARED
    src/pae_bootstrap.cpp
)
target_include_directories(pae_native PRIVATE src "${SHADOWHOOK_ROOT}/include")
target_link_libraries(pae_native PRIVATE shadowhook android log dl)

add_library(main SHARED
    src/main_proxy.cpp
)
target_include_directories(main PRIVATE src)
target_link_libraries(main PRIVATE pae_native log dl)
