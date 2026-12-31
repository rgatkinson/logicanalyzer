
#ifndef __ANALYZER_STRUCTS__
    #define __ANALYZER_STRUCTS__

    #include "pico/stdlib.h"


    //Capture request issued by the host computer
    typedef struct _CAPTURE_REQUEST
    {
        //Indicates the trigger type: 0 = edge, 1 = pattern (complex), 2 = pattern (fast), 3 = blast (edge)
        uint8_t triggerType;
        //Trigger channel (or base channel for pattern trigger)
        uint8_t trigger;
        
        //Union of the trigger characteristics (inverted or pin count)
        union
        {
            uint8_t inverted;
            uint8_t count;
        };

        //Trigger value of the pattern trigger
        uint16_t triggerValue;
        //Channels to capture
        uint8_t channels[24];
        //Channel count
        uint8_t channelCount;
        //Sampling frequency
        uint32_t frequency;
        //Number of samples stored before the trigger
        uint32_t preSamples;
        //Number of samples stored after the trigger
        uint32_t postSamples;
        //Number of capture loops
        uint8_t loopCount;
        //Measure burst times
        uint8_t measure;
        //Capture mode (0 = 8 channel, 1 = 16 channel, 2 = 24 channel)
        uint8_t captureMode;

    }CAPTURE_REQUEST;

    //Breadbox protocol extensions (I10). Their command numbers are far from upstream's (0-6), so
    //that upstream's next commands do not collide with them; a host that never sends them sees
    //the stock protocol unchanged
    #define CMD_BREADBOX_INFO 0x40              //Replies KEY:VALUE lines, then END
    #define CMD_BREADBOX_CAPTURE 0x41           //A CAPTURE_REQUEST and optionally CAPTURE_OPTIONS, answered as command 1, plus a STATUS_BLOCK at the end
    #define CMD_BREADBOX_SET_CLOCK 0x42         //A u32 system clock in kHz (0: nominal), little-endian; replies CLOCK:<Hz> or ERR_CLOCK

    //Version 1: the info reply and the status block (I10). Version 2: CAPTURE_OPTIONS with a capture
    //timeout, and the status block's flags (I12, and F2's); captures polled continuously, and a cancel
    //answered with CAPTURE_CANCELLED (I9). Version 3: CMD_BREADBOX_SET_CLOCK, and SYSCLK_MIN and
    //SYSCLK_MAX in the info reply (I15); CAPTURE_OPTIONS' flags, and history captures (I16). Version 4:
    //CAPTURE_FLAG_FIND_TRIGGER and STATUS_FLAG_TRIGGER_NOT_FOUND (I21). Version 5: CAPTURE_FLAG_RLE (I18).
    //Version 6: a history capture's Edge trigger on the trigger input (index 24, rising), for a chained board,
    //and the status block's triggerInputOffset (I20). Version 7: CAPTURE_FLAG_WIDE_STAMPS (F64). Version 8:
    //CAPTURE_FLAG_BURST_EDGES (U1), and CHIP, CHIP_REVISION and ROM_VERSION in the info reply (U11); since firmware 7.0
    //FIRMWARE and BUILD there too. A host must ignore keys it does not know
    #define BREADBOX_PROTOCOL_VERSION 8

    //May follow the CAPTURE_REQUEST of CMD_BREADBOX_CAPTURE, little-endian as laid out here. A later
    //version may only append fields, so the firmware takes `length` bytes and uses those it knows
    typedef struct _CAPTURE_OPTIONS
    {
        uint16_t length;                //Of the whole options, this field included: at least CAPTURE_OPTIONS_MIN_LENGTH
        uint16_t reserved;
        uint32_t timeoutMs;             //If not 0, a capture still running this long after it starts, triggered or not, is stopped and ends without samples (I12)
        uint32_t flags;                 //Version 3: CAPTURE_FLAG_*; 0 when the options are the 8 bytes of version 2

    } CAPTURE_OPTIONS;

    _Static_assert(sizeof(CAPTURE_OPTIONS) == 12, "CAPTURE_OPTIONS is received as laid out");

    //Version 2's options end after timeoutMs; fields after that are 0 when a host sends fewer bytes
    #define CAPTURE_OPTIONS_MIN_LENGTH 8

    //The request's trigger (Edge, Complex or Fast) taken in a history capture (I16): every sample from
    //arming, one per state machine cycle (up to the system clock), with the trigger found in the data
    #define CAPTURE_FLAG_HISTORY 0x00000001

    //Version 4: an Edge, Complex or Fast capture's trigger sample placed where its edge or pattern began in
    //the samples, rather than where the capture loop saw it, a few samples later (I21). Not with bursts or a
    //Blast trigger, which are refused; a history capture always does this
    #define CAPTURE_FLAG_FIND_TRIGGER 0x00000002

    //Version 5: the samples may be sent run-length encoded (I18). A reply with samples then has a u8 encoding after
    //its sample count: SAMPLE_ENCODING_RAW, and the samples as without the flag; or SAMPLE_ENCODING_RLE, a u32 byte
    //length, and that many bytes of runs, each the sample (1, 2 or 4 bytes, as the mode's) then the run's length less
    //one as a LEB128 varint (7 bits a byte, least significant first, the top bit set on all but the last). The
    //device sends whichever is smaller. A reply with no samples has no encoding byte. The status block's CRC is of
    //the samples, decoded
    #define CAPTURE_FLAG_RLE 0x00000004
    #define SAMPLE_ENCODING_RAW 0
    #define SAMPLE_ENCODING_RLE 1

    //Version 7: a measured burst capture's stamps are sent as 8 bytes each rather than 4 (F64): little-endian, the
    //SysTick counter (24 bits, counting down) in bits 0-23 and its wraps since the capture began in bits 24-55, where
    //the 4-byte stamps keep only 8 bits of wraps and so cannot tell gaps more than 2^32 ticks apart (10.7 s at 400 MHz)
    #define CAPTURE_FLAG_WIDE_STAMPS 0x00000008

    //Version 8: each burst of an Edge capture needs an edge of its own (U1). Without it only the first does, and a
    //later one starts as soon as the line is seen active, so at once if it still is, as upstream's do (version 7
    //and earlier always waited for an edge). Refused with other triggers and with a history capture
    #define CAPTURE_FLAG_BURST_EDGES 0x00000010

    #define STATUS_FLAG_TIMEOUT 0x00000001      //The capture's timeout expired before it finished: no samples were sent
    #define STATUS_FLAG_TAIL_UNKNOWN 0x00000002 //The capture finished, but the DMA's state placed none of its samples: none were sent (F2)
    //Version 4: CAPTURE_FLAG_FIND_TRIGGER was asked, but the samples did not show where the trigger's
    //condition began (its pins outside the mode's width, or a glitch too short to be sampled): the trigger
    //sample is where the capture loop saw it
    #define STATUS_FLAG_TRIGGER_NOT_FOUND 0x00000004

    //Sent after the timestamps of a capture started with CMD_BREADBOX_CAPTURE, little-endian as
    //laid out here (natural alignment, no padding). A later version may only append fields, so a
    //host reads `length` bytes and uses those it knows
    typedef struct _STATUS_BLOCK
    {
        uint16_t length;                //Of the whole block, this field included
        uint8_t version;                //BREADBOX_PROTOCOL_VERSION
        uint8_t overrun;                //OVERRUN_STATE: 0 no samples lost, 1 lost, 2 not known (I3)
        uint32_t systemClockHz;         //The clock the PIO divides
        uint32_t samplePeriod256;       //Sample period in 256ths of a system clock cycle, as the PIO's divider made it
        uint32_t sampleCount;           //Samples sent
        uint32_t triggerIndex;          //Index of the trigger sample among them
        uint32_t validPreSamples;       //Pre-trigger samples really captured: the first triggerIndex - validPreSamples are fill
        uint32_t armedMicros;           //Time from the start of the capture to its end. A Fast capture's end is polled, about once a second, so its time can be that much long
        int16_t temperatureCentiC;      //Die temperature, in 0.01 C, after the capture; INT16_MIN if not read
        uint8_t stampCount;             //Burst timestamps sent
        uint8_t reserved;
        uint32_t crc32;                 //CRC-32 (IEEE 802.3, as zlib's crc32) of the sample bytes as sent
        uint32_t flags;                 //STATUS_FLAG_ bits (version 2)
        int32_t triggerInputOffset;     //Version 6: a history capture's samples from the trigger sample to the first with the trigger input (GPIO1, the chain line) set; -1 for other captures and with no samples (I20)

    } STATUS_BLOCK;

    _Static_assert(sizeof(STATUS_BLOCK) == 44, "STATUS_BLOCK is sent as laid out");

    #ifdef USE_CYGW_WIFI

        typedef struct _WIFI_SETTINGS
        {
            char apName[33];
            char passwd[64];
            char ipAddress[16];
            uint16_t port;
            uint16_t checksum;

        } WIFI_SETTINGS;

        typedef struct _WIFI_SETTINGS_REQUEST
        {
            char apName[33];
            char passwd[64];
            char ipAddress[16];
            uint16_t port;

        } WIFI_SETTINGS_REQUEST;

        typedef enum
        {
            CYW_READY,
            CONNECTED,
            DISCONNECTED,
            DATA_RECEIVED,
            POWER_STATUS_DATA

        } WIFI_EVENT;

        typedef enum
        {
            LED_ON,
            LED_OFF,
            CONFIG_RECEIVED,
            SEND_DATA,
            GET_POWER_STATUS

        } FRONTEND_EVENT;

        typedef struct _EVENT_FROM_WIFI
        {
            WIFI_EVENT event;
            char data[128];
            uint8_t dataLength;

        } EVENT_FROM_WIFI;

        typedef struct _EVENT_FROM_FRONTEND
        {
            FRONTEND_EVENT event;
            char data[32];
            uint8_t dataLength;

        } EVENT_FROM_FRONTEND;

        typedef struct _POWER_STATUS
        {
            float vsysVoltage;
            bool vbusConnected;

        } POWER_STATUS;

    #endif

#endif