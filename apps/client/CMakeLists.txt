cmake_minimum_required(VERSION 3.16)
project(PrintWorkClient LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_AUTOMOC ON)

if(MSVC)
    add_compile_options(/utf-8)
endif()

find_package(Qt5 REQUIRED COMPONENTS Widgets Network Test)

add_library(printwork_core STATIC
    src/api.cpp
)
target_include_directories(printwork_core PUBLIC src)
target_link_libraries(printwork_core PUBLIC Qt5::Core)

add_executable(printwork-client WIN32
    src/main.cpp
    src/LoginWindow.cpp
    src/ApiClient.cpp
    src/CreateOrderDialog.cpp
    src/MainWindow.cpp
)
target_link_libraries(printwork-client PRIVATE printwork_core Qt5::Widgets Qt5::Network)

enable_testing()
add_executable(test_api tests/test_api.cpp)
target_link_libraries(test_api PRIVATE printwork_core Qt5::Test)
add_test(NAME test_api COMMAND test_api)
