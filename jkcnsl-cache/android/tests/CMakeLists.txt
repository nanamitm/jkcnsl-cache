# Qt クライアントの単体テスト（親の CMakeLists.txt で JKCNSL_BUILD_TESTS=ON のときだけ読み込む）。
# QSettings を使うクラス（設定・NG・非表示チャンネル）は、実行した人の本物の設定に
# 書き込んでしまうため対象にしない
cmake_minimum_required(VERSION 3.22)  # ENVIRONMENT_MODIFICATION を使うため
find_package(Qt6 REQUIRED COMPONENTS Test)

set(JKCNSL_SRC_DIR ${CMAKE_CURRENT_SOURCE_DIR}/../src)

qt_add_executable(tst_protocol
    tst_protocol.cpp
    ${JKCNSL_SRC_DIR}/protocol.h
    ${JKCNSL_SRC_DIR}/protocol.cpp
)
target_include_directories(tst_protocol PRIVATE ${JKCNSL_SRC_DIR})
target_link_libraries(tst_protocol PRIVATE Qt6::Core Qt6::Test)
add_test(NAME tst_protocol COMMAND tst_protocol)

qt_add_executable(tst_models
    tst_models.cpp
    ${JKCNSL_SRC_DIR}/types.h
    ${JKCNSL_SRC_DIR}/channelmodel.h
    ${JKCNSL_SRC_DIR}/channelmodel.cpp
    ${JKCNSL_SRC_DIR}/commentmodel.h
    ${JKCNSL_SRC_DIR}/commentmodel.cpp
)
target_include_directories(tst_models PRIVATE ${JKCNSL_SRC_DIR})
target_link_libraries(tst_models PRIVATE Qt6::Core Qt6::Test)
add_test(NAME tst_models COMMAND tst_models)

# Windows でテストの exe が Qt の DLL を見つけられるようにする
if(WIN32)
    set_tests_properties(tst_protocol tst_models PROPERTIES
        ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:Qt6::Core>")
endif()
