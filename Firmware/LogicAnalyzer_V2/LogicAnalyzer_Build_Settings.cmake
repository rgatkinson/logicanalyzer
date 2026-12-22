# This file controls the build settings, set your board version
# Current versions: "BOARD_PICO", "BOARD_PICO_W", "BOARD_PICO_W_WIFI", "BOARD_ZERO", "BOARD_PICO_2"
# (BOARD_TYPE and TURBO_MODE given on CMake's command line, as publish.ps1 does, are used instead of
# those here, and a build folder remembers them)
if(NOT DEFINED BOARD_TYPE)
    set(BOARD_TYPE "BOARD_PICO_2")
endif()

# Set to 1 to enable 200Mhz mode (warning! extreme overclock and overvoltage!)
# Not available for the Pico W
if(NOT DEFINED TURBO_MODE)
    set(TURBO_MODE 1)
endif()

# Uncomment to be able to debug the build
# set(DEBUG_BUILD 1)
