# Generated Cmake Pico project file

cmake_minimum_required(VERSION 3.13)

set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

# Initialise pico_sdk from installed location
# (note this can come from environment, CMake cache etc)

# == DO NOT EDIT THE FOLLOWING LINES for the Raspberry Pi Pico VS Code Extension to work ==
if(WIN32)
    set(USERHOME $ENV{USERPROFILE})
else()
    set(USERHOME $ENV{HOME})
endif()
set(sdkVersion 2.0.0)
set(toolchainVersion 13_2_Rel1)
set(picotoolVersion 2.0.0)
set(picoVscode ${USERHOME}/.pico-sdk/cmake/pico-vscode.cmake)
if (EXISTS ${picoVscode})
    include(${picoVscode})
endif()
# ====================================================================================

# Without the VS Code extension, give the tool locations on the command line instead:
# PICO_SDK_PATH, PICO_TOOLCHAIN_PATH, pioasm_DIR and picotool_DIR (as
# LogicAnalyzer_V2_Firmware.vcxproj does).

# With BREADBOX_TOOLCHAIN on, as LogicAnalyzer_V2_Firmware.vcxproj sets it, PICO_TOOLCHAIN_PATH is not
# needed: the compiler is the Arm GNU Toolchain that the Breadbox repository's platform pins. The
# platform's toolchain layer, included here, downloads it on first use into a cache all its users share,
# and stops the build if this build folder was set up with another one, as after the platform moves to a
# newer release: Rebuild then. The repository is found by tools/Find-Breadbox.ps1, whose header says
# where it looks; -DBREADBOX_ROOT=<folder> names it instead.
option(BREADBOX_TOOLCHAIN "Take the Arm GNU Toolchain from the Breadbox repository's platform" OFF)
if(BREADBOX_TOOLCHAIN)
    set(BREADBOX_ROOT "" CACHE PATH "The Breadbox repository, whose platform the compiler comes from; empty: Find-Breadbox.ps1 finds it")
    if(NOT BREADBOX_ROOT)
        get_filename_component(FIND_BREADBOX "${CMAKE_CURRENT_SOURCE_DIR}/../../tools/Find-Breadbox.ps1" ABSOLUTE)
        execute_process(
            COMMAND "$ENV{SystemRoot}/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -ExecutionPolicy Bypass
                    -File "${FIND_BREADBOX}"
            OUTPUT_VARIABLE FIND_BREADBOX_OUTPUT OUTPUT_STRIP_TRAILING_WHITESPACE
            RESULT_VARIABLE FIND_BREADBOX_RESULT
        )
        if(NOT FIND_BREADBOX_RESULT EQUAL 0)
            message(FATAL_ERROR "${FIND_BREADBOX_OUTPUT}")
        endif()
        set(BREADBOX_ROOT "${FIND_BREADBOX_OUTPUT}")
    endif()
    include("${BREADBOX_ROOT}/platform/toolchain/ArmGnuToolchain.cmake")
    set(PICO_TOOLCHAIN_PATH "${ARM_TOOLCHAIN_ROOT}")
endif()

include(LogicAnalyzer_Build_Settings.cmake)

if(NOT BOARD_TYPE)
    message(FATAL_ERROR "Board not set, configure the build on LogicAnalyzer_Build_Settings.cmake")
endif()

# PICO_BOARD is set with FORCE so that a change of BOARD_TYPE reaches a build folder that was
# configured before. A change between chips (pico/pico_w to pico2) still needs a new build folder;
# the SDK stops with an error saying so.
if((BOARD_TYPE STREQUAL "BOARD_PICO_W") OR (BOARD_TYPE STREQUAL "BOARD_PICO_W_WIFI"))
    message(STATUS "Setting PICO_BOARD to pico_w")
    set(PICO_BOARD pico_w CACHE STRING "Board type" FORCE)
    message(STATUS "Forcing Debug for W build")
    set(CMAKE_BUILD_TYPE Debug)
    # A Debug build leaves NDEBUG undefined, which turns on the CYW43 driver's and lwIP's
    # diagnostic printf output. stdio goes to the USB CDC port, the same stream as the protocol's
    # replies and sample data, so a message such as "connect status: ..." would corrupt them
    # (F77). Define NDEBUG to compile that output out while keeping the Debug build type. TinyUSB
    # chooses its own debug level from the build type instead (CFG_TUSB_DEBUG=1 in Debug, which
    # prints "ASSERT FAILED" lines); LOG is its override, read during pico_sdk_init.
    add_compile_definitions(NDEBUG)
    set(LOG 0)
    if(TURBO_MODE)
        message(FATAL_ERROR "Cannot enable turbo mode for the Pico W")
    endif()
elseif(BOARD_TYPE STREQUAL "BOARD_PICO_2")
    message(STATUS "Setting PICO_BOARD to pico2")
    set(PICO_BOARD pico2 CACHE STRING "Board type" FORCE)
else()
    message(STATUS "Setting PICO_BOARD to pico")
    set(PICO_BOARD pico CACHE STRING "Board type" FORCE)
endif()

if(TURBO_MODE)
    # A DEBUG_BUILD runs from flash rather than RAM. Turbo mode raises the system clock to 400 MHz
    # without changing the divider of the flash interface's clock, so the flash clock rises with
    # it, probably beyond the flash's rating (not measured). Refuse the combination until the
    # divider is handled.
    if(DEBUG_BUILD)
        message(FATAL_ERROR "DEBUG_BUILD cannot be combined with TURBO_MODE: set TURBO_MODE to 0 in LogicAnalyzer_Build_Settings.cmake for a debug build")
    endif()
    message(WARNING "WARNING!! Turbo mode enabled! Device will be extremely overclocked and overvoltaged!")
    add_compile_definitions(TURBO_MODE)
endif()

if(NOT DEBUG_BUILD)
    if((BOARD_TYPE STREQUAL "BOARD_PICO") OR (BOARD_TYPE STREQUAL "BOARD_ZERO") OR (BOARD_TYPE STREQUAL "BOARD_PICO_2"))
        message(STATUS "Forcing Release for RAM-only build")
        set(CMAKE_BUILD_TYPE Release)
    endif()
endif()


# Pull in Raspberry Pi Pico SDK (must be before project)
include(pico_sdk_import.cmake)

project(LogicAnalyzer C CXX ASM)

# Initialise the Raspberry Pi Pico SDK
pico_sdk_init()

# Add executable. Default name is the project name, version 0.1

FILE(GLOB CSources *.c)
ADD_EXECUTABLE(LogicAnalyzer ${CSources})

# Enable ram-only build for the base pico and zero, increases timming precission
if(NOT DEBUG_BUILD)
    if((BOARD_TYPE STREQUAL "BOARD_PICO") OR (BOARD_TYPE STREQUAL "BOARD_ZERO") OR (BOARD_TYPE STREQUAL "BOARD_PICO_2"))
        message(STATUS "Setting RAM-only compilation")
        pico_set_binary_type(LogicAnalyzer copy_to_ram)
    endif()
endif()

# Create C header file with the name <pio program>.pio.h
pico_generate_pio_header(${PROJECT_NAME}  
        ${CMAKE_CURRENT_LIST_DIR}/LogicAnalyzer.pio
)

pico_set_program_name(LogicAnalyzer "LogicAnalyzer")
# This firmware's own version (Decision 6 in doc/planning/Engine Review and Improvement Plan.md):
#   - the minor number goes up with a commit that changes what the firmware does;
#   - the major number goes up when a program made for the version before would no longer work with it.
#     Then raise OUR_MAJOR_VERSION in Software/LogicAnalyzer/SharedDriver/VersionValidator.cs too.
# FIRMWARE_BUILD, which FirmwareBuild.cmake makes, tells two builds of one version apart
set(FIRMWARE_MAJOR 7)
set(FIRMWARE_MINOR 0)
pico_set_program_version(LogicAnalyzer "${FIRMWARE_MAJOR}.${FIRMWARE_MINOR}")
add_compile_definitions(FIRMWARE_VERSION="V${FIRMWARE_MAJOR}_${FIRMWARE_MINOR}" FIRMWARE_VERSION_NUMBER="${FIRMWARE_MAJOR}.${FIRMWARE_MINOR}")
# This firmware's own name, in the ID reply between the board name and the version:
# LOGIC_ANALYZER_PICO_2_BREADBOX_V7_0. The programs look for "WIFI" anywhere in it to tell a board
# with WiFi, so the name must never contain that.
add_compile_definitions(FIRMWARE_NAME="BREADBOX")

add_custom_target(FirmwareBuild
    COMMAND ${CMAKE_COMMAND} -DOUTPUT=${CMAKE_CURRENT_BINARY_DIR}/FirmwareBuild/FirmwareBuild.h -P ${CMAKE_CURRENT_LIST_DIR}/FirmwareBuild.cmake
    BYPRODUCTS ${CMAKE_CURRENT_BINARY_DIR}/FirmwareBuild/FirmwareBuild.h
    COMMENT "Noting which sources this build is from")
add_dependencies(LogicAnalyzer FirmwareBuild)
target_include_directories(LogicAnalyzer PRIVATE ${CMAKE_CURRENT_BINARY_DIR}/FirmwareBuild)

pico_enable_stdio_uart(LogicAnalyzer 0)
pico_enable_stdio_usb(LogicAnalyzer 1)

if(BOARD_TYPE STREQUAL "BOARD_PICO")
    message(STATUS "Configuring for Pico")
    add_compile_definitions(BUILD_PICO)
endif()
if(BOARD_TYPE STREQUAL "BOARD_PICO_2")
    message(STATUS "Configuring for Pico 2")
    add_compile_definitions(BUILD_PICO_2)
    # TinyUSB's workaround for erratum RP2040-E15 starts no bulk send in the last fifth of each USB
    # frame. The SDK turns it on for both chips, but the RP2350 has the erratum fixed in hardware (its
    # data sheet, 12.7.2). Without it samples reach the host 16% faster: 886 kB/s, not 764 (measured
    # 2026-12-30, through a hub). The RP2040 boards above and below need it: do not turn it off there.
    add_compile_definitions(TUD_OPT_RP2040_USB_DEVICE_UFRAME_FIX=0)
endif()
if(BOARD_TYPE STREQUAL "BOARD_PICO_W")
    message(STATUS "Configuring for Pico W without WiFi support")
    add_compile_definitions(BUILD_PICO_W)
    set (CYW_LIB pico_cyw43_arch_none)
endif()
if(BOARD_TYPE STREQUAL "BOARD_PICO_W_WIFI")
    message(STATUS "Configuring for Pico W with WiFi support")
    add_compile_definitions(BUILD_PICO_W_WIFI)
    set (CYW_LIB pico_cyw43_arch_lwip_poll)
endif()
if(BOARD_TYPE STREQUAL "BOARD_ZERO")
    message(STATUS "Configuring for Zero")
    add_compile_definitions(BUILD_ZERO)
endif()

# Add any user requested libraries
target_link_libraries(LogicAnalyzer
        pico_stdlib
        hardware_dma
        hardware_pio
        hardware_clocks
        hardware_flash
        hardware_adc
        hardware_exception
        hardware_vreg
        pico_multicore
        pico_base_headers
        pico_multicore
        cmsis_core
        ${CYW_LIB}
        )

pico_add_extra_outputs(LogicAnalyzer)

target_include_directories(LogicAnalyzer PRIVATE ${CMAKE_CURRENT_LIST_DIR} )

target_compile_definitions(LogicAnalyzer PUBLIC USBD_MANUFACTURER="Dr. Gusman" USBD_PRODUCT="LogicAnalyzer" USBD_VID=0x1209 USBD_PID=0x3020)