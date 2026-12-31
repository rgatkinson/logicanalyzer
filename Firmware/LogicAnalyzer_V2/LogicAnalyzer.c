#include "LogicAnalyzer_Board_Settings.h"

#include <stdio.h>
#include <string.h>
#include "pico/stdlib.h"
#include "hardware/dma.h"
#include "hardware/pio.h"
#include "hardware/clocks.h"
#include "hardware/flash.h"
#include "hardware/vreg.h"
#include "pico/multicore.h"
#include "LogicAnalyzer.pio.h"
#include "LogicAnalyzer_Structs.h"
#include "FirmwareBuild.h"
#include "LogicAnalyzer_Capture.h"
#include "hardware/structs/syscfg.h"
#include "hardware/structs/systick.h"
#include "tusb.h"
#include "hardware/structs/usb.h"
#include "hardware/structs/usb_dpram.h"
#include "pico/unique_id.h"
#include "pico/bootrom.h"
#include "hardware/adc.h"
#include "hardware/sync.h"

#ifdef WS2812_LED
    #include "LogicAnalyzer_W2812.h"
#endif

#if defined (CYGW_LED) || defined(USE_CYGW_WIFI)

    #include "pico/cyw43_arch.h"

    #ifdef USE_CYGW_WIFI

        #include "Event_Machine.h"
        #include "Shared_Buffers.h"
        #include "LogicAnalyzer_WiFi.h"
        #include "hardware/regs/usb.h"
        #include "hardware/structs/usb.h"

        bool usbDisabled = false;
        bool cywReady = false;
        bool skipWiFiData = false;
        bool dataFromWiFi = false;
        EVENT_FROM_WIFI wifiEventBuffer;
        WIFI_SETTINGS_REQUEST* wReq;

        #define MULTICORE_LOCKOUT_TIMEOUT (uint64_t)10 * 365 * 24 * 60 * 60 * 1000 * 1000

    #endif

#endif

#if defined (GPIO_LED)
    #define INIT_LED() {\
                            gpio_init(LED_IO); \
                            gpio_set_dir(LED_IO, GPIO_OUT); \
                        }
    #define LED_ON() gpio_put(LED_IO, 1)
    #define LED_OFF() gpio_put(LED_IO, 0)
#elif defined (CYGW_LED)

    #define INIT_LED() { }

    #ifdef USE_CYGW_WIFI
        //Dropped if the WiFi core's queue is full rather than waited for: while that core spends 10 s joining an AP,
        //the LED's events filled the queue and held up commands and cancels (F89)
        #define LED_ON() {\
        EVENT_FROM_FRONTEND lonEvt;\
        lonEvt.event = LED_ON;\
        event_try_push(&frontendToWifi, &lonEvt);\
        }

        #define LED_OFF() {\
        EVENT_FROM_FRONTEND loffEvt;\
        loffEvt.event = LED_OFF;\
        event_try_push(&frontendToWifi, &loffEvt);\
        }
    #else
        //Set when cyw43_arch_init succeeds: without it the LED, on the CYW43 module, is not reachable (F35)
        static bool cywLedReady = false;

        #define LED_ON() { if(cywLedReady) cyw43_arch_gpio_put(CYW43_WL_GPIO_LED_PIN, 1); }
        #define LED_OFF() { if(cywLedReady) cyw43_arch_gpio_put(CYW43_WL_GPIO_LED_PIN, 0); }
    #endif

#elif defined (WS2812_LED)
    #define INIT_LED() init_rgb()
    #define LED_ON() send_rgb(0,32,0)
    #define LED_OFF() send_rgb(0,0,32)
#endif

//Buffer used to store received data. The longest frame a host sends, the WiFi settings (command and
//116-byte WIFI_SETTINGS_REQUEST), is 238 bytes with every byte escaped (F21)
uint8_t messageBuffer[256];
//Position in the buffer
uint16_t bufferPos = 0;
//Capture status
bool capturing = false;

//True if the capture running was started over USB
bool captureFromUSB = false;
//DTR as the USB host last set it, and whether the host has dropped it since the last byte of the capture's
//request was read, as a host does when it closes the port or dies (see tud_cdc_line_state_cb, processUSBInput)
volatile bool usbDtr = false;
volatile bool usbHostLeft = false;
//True once a USB host has opened the port, until the next read of its input: part of a frame in messageBuffer is then
//from the host before it
volatile bool usbHostArrived = false;

//The system clock the build runs at, and the lowest CMD_BREADBOX_SET_CLOCK may set (I15). The
//highest is the nominal: the core voltage and the flash timing are set for it, and no faster
#if defined (TURBO_MODE)
    #define NOMINAL_SYS_CLOCK_KHZ 400000
#else
    #define NOMINAL_SYS_CLOCK_KHZ 200000
#endif
#define MIN_SYS_CLOCK_KHZ (NOMINAL_SYS_CLOCK_KHZ * 3 / 4)

//Set when the USB host drops DTR, as it does when it closes the port: the idle loop then puts the
//system clock back to nominal, so that the next host, which may be upstream's software, finds the
//board as it starts (I15)
volatile bool clockRevertPending = false;

//True if the capture running was started with CMD_BREADBOX_CAPTURE, so a STATUS_BLOCK follows its data (I10)
bool captureWithStatus = false;

//True if the host asked for the samples run-length encoded (CAPTURE_FLAG_RLE, I18)
bool captureRunLength = false;

//True if the host asked for 8-byte burst stamps (CAPTURE_FLAG_WIDE_STAMPS, F64)
bool captureWideStamps = false;

//The timeout of the capture running (0: none), and when it expires (I12)
uint32_t captureTimeoutMs = 0;
absolute_time_t captureDeadline;

//When the capture running was started, and the LED's state while it is armed, for the blinking of
//CMD_BREADBOX_CAPTURE captures (see setArmedLed); -1 until it is first set
absolute_time_t armStart;
int armedLedState = -1;

bool blink = false;
uint32_t blinkCount = 0;

#ifdef USE_CYGW_WIFI

/// @brief Stores a new WiFi configuration in the flash of the device
/// @param settings Settings to store
void storeSettings(WIFI_SETTINGS* settings)
{
    uint8_t buffer[FLASH_PAGE_SIZE];
    memcpy(buffer, settings, sizeof(WIFI_SETTINGS));
    //multicore_lockout_start_blocking ();
    multicore_lockout_start_timeout_us(MULTICORE_LOCKOUT_TIMEOUT);

    uint32_t intStatus = save_and_disable_interrupts();

    flash_range_erase(FLASH_SETTINGS_OFFSET, FLASH_SECTOR_SIZE);

    for(int buc = 0; buc < 1000; buc++)
    {
        asm("nop");
        asm("nop");
        asm("nop");
        asm("nop");
        asm("nop");
    }

    flash_range_program(FLASH_SETTINGS_OFFSET, buffer, FLASH_PAGE_SIZE);

    for(int buc = 0; buc < 1000; buc++)
    {
        asm("nop");
        asm("nop");
        asm("nop");
        asm("nop");
        asm("nop");
    }

    restore_interrupts(intStatus);

    bool unlocked = false;

    do {
        unlocked = multicore_lockout_end_timeout_us(MULTICORE_LOCKOUT_TIMEOUT);
    } while(!unlocked);

    sleep_ms(500);

}

#endif

/// @brief Sends a response message to the host application in string mode
/// @param response The message to be sent (null terminated)
/// @param toWiFi If true the message is sent to a WiFi endpoint, else to the USB connection through STDIO
void sendResponse(const char* response, bool toWiFi)
{
    #ifdef USE_CYGW_WIFI
    if(toWiFi)
    {
        EVENT_FROM_FRONTEND evt;
        evt.event = SEND_DATA;
        evt.dataLength = strlen(response);
        memset(evt.data, 0, 32);
        memcpy(evt.data, response, evt.dataLength);
        event_push(&frontendToWifi, &evt);
    }
    else
    #endif
        printf(response);
}

/// @brief Empties the packet that the USB controller holds for a host which has left. It would keep it until the next host
/// reads, which would take its 64 bytes for the start of the answer to its own first command. The packet stays, with no data:
/// its number (DATA0 or DATA1) must still be used up, or TinyUSB's next packet would be dropped as one sent before.
/// Only on the RP2350: the RP2040's abort does not work on its first steppings (erratum RP2040-E2)
static void emptyWaitingPacket()
{
    #if defined (BUILD_PICO_2)

        //The endpoint of the CDC data to the host in the SDK's descriptors (stdio_usb_descriptors.c, USBD_CDC_EP_IN: 0x82)
        const uint endpoint = 2;
        const uint32_t abortBit = 1u << (2 * endpoint);
        io_rw_32* control = &usb_dpram->ep_buf_ctrl[endpoint].in;
        uint32_t interrupts = save_and_disable_interrupts();

        if(*control & USB_BUF_CTRL_AVAIL)
        {
            //While it is aborted the controller answers the host's reads with NAK, and leaves the packet alone
            uint32_t began = time_us_32();
            hw_set_bits(&usb_hw->abort, abortBit);

            while(!(usb_hw->abort_done & abortBit) && time_us_32() - began < 1000)
                tight_loop_contents();

            uint32_t packet = *control;

            //It may have been sent just before
            if((usb_hw->abort_done & abortBit) && (packet & USB_BUF_CTRL_AVAIL))
            {
                //The available bit last, and later, as the controller runs at another clock (data sheet, 12.7.3.7.1)
                packet &= ~(USB_BUF_CTRL_LEN_MASK | USB_BUF_CTRL_AVAIL);
                *control = packet;
                busy_wait_at_least_cycles(12);
                *control = packet | USB_BUF_CTRL_AVAIL;
            }

            usb_hw->abort_done = abortBit;
            hw_clear_bits(&usb_hw->abort, abortBit);
        }

        restore_interrupts(interrupts);

    #endif
}

/// @brief TinyUSB callback for the host's SET_CONTROL_LINE_STATE requests. A host sets DTR when
/// it opens the port and clears it when it closes the port, including when the program that had
/// it open dies. A drop from set to clear is recorded, so that an armed capture whose host has
/// gone is cancelled (F26, I6). The armed loop looks only every second or so, by which time the
/// next host may have set DTR again, so the drop itself has to be caught here.
/// @param itf CDC interface
/// @param dtr Data Terminal Ready
/// @param rts Request To Send
void tud_cdc_line_state_cb(uint8_t itf, bool dtr, bool rts)
{
    if(usbDtr && !dtr)
    {
        usbHostLeft = true;
        clockRevertPending = true;

        //What is waiting to be sent was for it. Now, not when the next host sets DTR: that one starts to read a little before
        //it does
        tud_cdc_n_write_clear(itf);
        emptyWaitingPacket();
    }
    else if(dtr && !usbDtr)
    {
        //A host has opened the port. What is waiting to be read is from the one before it: input is read only while DTR is
        //set, so a request that came as that host closed the port is still there. It would now start a capture that nobody
        //waits for, and this host's first command would be taken as its cancel. A host sets DTR before it sends anything
        tud_cdc_n_read_flush(itf);
        usbHostArrived = true;
    }

    usbDtr = dtr;
}

/// @brief Sets the system clock, which the PIO divides for every sample rate (I15). The SDK runs the
/// system clock from the USB PLL while it relocks the system PLL, and keeps the peripheral clock on
/// the USB PLL, so USB, the timer and the UART carry on; the PIO's dividers are computed from
/// clock_get_hz(clk_sys) at each capture. Not called while a capture runs.
/// @param khz The clock in kHz, 0 for the nominal; from MIN_SYS_CLOCK_KHZ to NOMINAL_SYS_CLOCK_KHZ
/// @return False if the clock is out of that range or the PLL cannot make it exactly; the clock is
/// then unchanged
static bool setSystemClockKhz(uint32_t khz)
{
    if(khz == 0)
        khz = NOMINAL_SYS_CLOCK_KHZ;

    if(khz < MIN_SYS_CLOCK_KHZ || khz > NOMINAL_SYS_CLOCK_KHZ)
        return false;

    if(clock_get_hz(clk_sys) == khz * 1000)
        return true;

    uint vco, postdiv1, postdiv2;

    if(!check_sys_clock_khz(khz, &vco, &postdiv1, &postdiv2))
        return false;

    set_sys_clock_pll(vco, postdiv1, postdiv2);
    return true;
}

/// @brief A maximum rate of the build (MAX_FREQ, MAX_BLAST_FREQ) at the system clock now running:
/// the same at the nominal clock, and lower after CMD_BREADBOX_SET_CLOCK has set a slower one (I15)
static uint32_t scaledRate(uint32_t nominalRate)
{
    return (uint32_t)((uint64_t)nominalRate * clock_get_hz(clk_sys) / ((uint64_t)NOMINAL_SYS_CLOCK_KHZ * 1000));
}

/// @brief Transfer a buffer of data through USB using the TinyUSB CDC functions
/// @details The SDK's stdio_usb also runs tud_task, from a low-priority interrupt that the USB
/// interrupt (or else a 1 ms timer) sets pending, and TinyUSB is not reentrant. The SDK's own
/// writes hold a mutex that keeps that task out, but the mutex is private to stdio_usb.c. So each
/// pass's calls into TinyUSB run with interrupts off, which keeps the task out the same way, since
/// it runs on this core (F34, I7). Interrupts are on again between passes, so the USB interrupt and
/// the task still run while a long transfer waits for the host. No capture is running when this is
/// called, so no capture interrupt is held up.
/// It sends only a capture's data, and stops once the host that asked for the capture has left (usbHostLeft):
/// another may have opened the port since, and would take the rest for the answer to its own first command.
/// @param data Buffer of data to transfer
/// @param len Length of the buffer
void cdc_transfer(unsigned char* data, int len)
{

    int left = len;
    int pos = 0;

    while(left > 0)
    {
        bool connected = true;
        uint32_t interrupts = save_and_disable_interrupts();

        if(usbHostLeft)
        {
            restore_interrupts(interrupts);
            break;
        }

        int avail = (int) tud_cdc_write_available();

        if(avail > left)
            avail = left;

        if(avail)
        {
            int transferred = (int) tud_cdc_write(data + pos, avail);
            tud_task();
            tud_cdc_write_flush();

            pos += transferred;
            left -= transferred;
        }
        else
        {
            tud_task();
            tud_cdc_write_flush();
            connected = tud_cdc_connected();
        }

        restore_interrupts(interrupts);

        if (!connected)
            break;
    }
}

/// @brief Continues a CRC-32 (IEEE 802.3, reflected, as zlib's crc32) over more data
/// @param crc The CRC so far: 0 to start
/// @param data Data to add
/// @param len Its length
/// @return The CRC including the data
static uint32_t crc32Update(uint32_t crc, const uint8_t* data, uint32_t len)
{
    static uint32_t table[256];
    static bool tableReady = false;

    if(!tableReady)
    {
        for(uint32_t i = 0; i < 256; i++)
        {
            uint32_t c = i;

            for(int bit = 0; bit < 8; bit++)
                c = (c & 1) ? (c >> 1) ^ 0xEDB88320u : c >> 1;

            table[i] = c;
        }

        tableReady = true;
    }

    crc = ~crc;

    for(uint32_t i = 0; i < len; i++)
        crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);

    return ~crc;
}

/// @brief The CRC-32 of a capture's samples as they were sent, as crc32Update gives it, computed by the DMA's sniffer: a word
/// takes it a cycle or two, where crc32Update takes 9 a byte, 9 ms for a full buffer
/// @param buffer The capture buffer
/// @param first Byte index of the first sample
/// @param length Bytes of samples, from first, wrapping at the end of the buffer
static uint32_t crc32Samples(const uint8_t* buffer, uint32_t first, uint32_t length)
{
    uint32_t beforeEnd = length < CAPTURE_BUFFER_SIZE - first ? length : CAPTURE_BUFFER_SIZE - first;
    int channel = dma_claim_unused_channel(false);

    if(channel < 0)
        return crc32Update(crc32Update(0, buffer + first, beforeEnd), buffer, length - beforeEnd);

    static uint32_t sink;
    dma_sniffer_enable(channel, DMA_SNIFF_CTRL_CALC_VALUE_CRC32R, true);
    dma_sniffer_set_output_reverse_enabled(true);
    dma_sniffer_set_output_invert_enabled(true);
    dma_sniffer_set_data_accumulator(0xFFFFFFFFu);

    for(int part = 0; part < 2; part++)
    {
        const uint8_t* data = part == 0 ? buffer + first : buffer;
        uint32_t left = part == 0 ? beforeEnd : length - beforeEnd;

        while(left)
        {
            //Words where the data is aligned to them; bytes before and after
            uint32_t misaligned = (uintptr_t)data & 3;
            bool words = !misaligned && left >= 4;
            uint32_t bytes = words ? left & ~3u : (misaligned && 4 - misaligned < left ? 4 - misaligned : left);

            dma_channel_config config = dma_channel_get_default_config(channel);
            channel_config_set_transfer_data_size(&config, words ? DMA_SIZE_32 : DMA_SIZE_8);
            channel_config_set_read_increment(&config, true);
            channel_config_set_write_increment(&config, false);
            channel_config_set_sniff_enable(&config, true);
            //No completion flag: it would stay set, and the next capture to claim the channel would take its handler at once
            channel_config_set_irq_quiet(&config, true);
            dma_channel_configure(channel, &config, &sink, data, words ? bytes / 4 : bytes, true);
            dma_channel_wait_for_finish_blocking(channel);

            data += bytes;
            left -= bytes;
        }
    }

    uint32_t crc = dma_sniffer_get_data_accumulator();
    dma_sniffer_disable();
    dma_channel_unclaim(channel);
    return crc;
}

/// @brief Reads the die temperature (I19)
/// @return The temperature in 0.01 C, or INT16_MIN on builds where core 1 uses the ADC
static int16_t readTemperatureCentiC()
{
    #ifdef USE_CYGW_WIFI

        //The WiFi core reads VSYS with the ADC (LogicAnalyzer_WiFi.c), and the two would clash
        return INT16_MIN;

    #else

        static bool adcReady = false;

        if(!adcReady)
        {
            adc_init();
            adc_set_temp_sensor_enabled(true);
            adcReady = true;
        }

        adc_select_input(ADC_TEMPERATURE_CHANNEL_NUM);

        uint32_t sum = 0;

        for(int i = 0; i < 16; i++)
            sum += adc_read();

        //The SDK's approximation (hardware/adc.h): T = 27 - (V - 0.706) / 0.001721, with V from the
        //12-bit reading, assuming a 3.3 V ADC reference (not measured on the board)
        float volts = (sum / 16.0f) * 3.3f / 4096.0f;
        float celsius = 27.0f - (volts - 0.706f) / 0.001721f;

        return (int16_t)(celsius * 100.0f);

    #endif
}

/// @brief Sends a capture's burst stamps over USB, after their count: none unless there are more than one, as
/// upstream's hosts expect (F35); 4 bytes each, or 8 with CAPTURE_FLAG_WIDE_STAMPS, the wraps above the 4-byte
/// stamp's 8 bits added (F64)
static void sendStamps(volatile uint32_t* timestamps, uint8_t count)
{
    if(count <= 1)
        return;

    if(!captureWideStamps)
    {
        cdc_transfer((unsigned char*)timestamps, count * 4);
        return;
    }

    volatile uint32_t* high = GetTimestampsHigh();

    for(int buc = 0; buc < count; buc++)
    {
        uint32_t stamp[2] = { timestamps[buc], high[buc] };
        cdc_transfer((unsigned char*)stamp, sizeof(stamp));
    }
}

/// @brief Sends the STATUS_BLOCK that ends a CMD_BREADBOX_CAPTURE capture's data (I10), over USB
/// @param buffer The capture buffer GetBuffer returned
/// @param first Byte index of the first sample sent
/// @param length Bytes of samples sent, from first, wrapping at the end of the buffer
/// @param sampleCount Samples sent
/// @param stampCount Timestamps sent
/// @param flags STATUS_FLAG_ bits
static void sendStatusBlock(uint8_t* buffer, uint32_t first, uint32_t length, uint32_t sampleCount, uint8_t stampCount, uint32_t flags)
{
    CAPTURE_STATUS capture;
    GetCaptureStatus(&capture);

    STATUS_BLOCK block;
    memset(&block, 0, sizeof(block));

    block.length = sizeof(block);
    block.version = BREADBOX_PROTOCOL_VERSION;
    block.overrun = (uint8_t)capture.overrun;
    block.systemClockHz = clock_get_hz(clk_sys);
    block.samplePeriod256 = capture.samplePeriod256;
    block.sampleCount = sampleCount;
    block.armedMicros = capture.armedMicros;
    block.temperatureCentiC = readTemperatureCentiC();
    block.stampCount = stampCount;
    block.flags = flags | (capture.tailUnknown ? STATUS_FLAG_TAIL_UNKNOWN : 0) | (capture.triggerNotFound ? STATUS_FLAG_TRIGGER_NOT_FOUND : 0);

    //Without samples there is no trigger sample, nor pre-trigger ones
    block.triggerInputOffset = -1;

    if(sampleCount)
    {
        block.triggerIndex = capture.triggerIndex;
        block.validPreSamples = capture.validPreSamples;
        block.triggerInputOffset = capture.triggerInputOffset;
    }

    //Over the same bytes, in the same order, as the samples were sent: decoded, if they were sent as runs (I18)
    block.crc32 = length == 0 ? crc32Update(0, NULL, 0) : crc32Samples(buffer, first, length);

    cdc_transfer((unsigned char*)&block, sizeof(block));
}

/// @brief A sample of the ring, at byte index pos: samples are aligned to their size, so none straddles its end
static inline uint32_t ringSample(const uint8_t* buffer, uint32_t pos, uint32_t bytesPerSample)
{
    if(bytesPerSample == 1)
        return buffer[pos];
    else if(bytesPerSample == 2)
        return *(const uint16_t*)(buffer + pos);
    else
        return *(const uint32_t*)(buffer + pos);
}

/// @brief The bytes of a run's length less one as a LEB128 varint
static inline uint32_t varintLength(uint32_t value)
{
    uint32_t bytes = 1;

    while(value >= 0x80)
    {
        value >>= 7;
        bytes++;
    }

    return bytes;
}

/// @brief The length of the run of equal samples starting at byte index pos, at most `left` samples. Where the samples are
/// aligned to words it compares a word at a time
static inline uint32_t runLength(const uint8_t* buffer, uint32_t pos, uint32_t left, uint32_t bytesPerSample)
{
    uint32_t value = ringSample(buffer, pos, bytesPerSample);
    uint32_t same = bytesPerSample == 1 ? value * 0x01010101u : (bytesPerSample == 2 ? value * 0x00010001u : value);
    uint32_t perWord = 4 / bytesPerSample;
    uint32_t run = 1;

    pos += bytesPerSample;

    while(run < left)
    {
        if(pos >= CAPTURE_BUFFER_SIZE)
            pos = 0;

        if(!(pos & 3) && left - run >= perWord)
        {
            const uint32_t* word = (const uint32_t*)(buffer + pos);
            uint32_t most = (left - run) / perWord;

            if(most > (CAPTURE_BUFFER_SIZE - pos) / 4)
                most = (CAPTURE_BUFFER_SIZE - pos) / 4;

            uint32_t words = 0;

            while(words + 4 <= most && ((word[words] ^ same) | (word[words + 1] ^ same) | (word[words + 2] ^ same) | (word[words + 3] ^ same)) == 0)
                words += 4;

            while(words < most && word[words] == same)
                words++;

            if(words)
            {
                run += words * perWord;
                pos += words * 4;
                continue;
            }
        }

        if(ringSample(buffer, pos, bytesPerSample) != value)
            break;

        run++;
        pos += bytesPerSample;
    }

    return run;
}

//Where the runs are put together before cdc_transfer sends them
static uint8_t runStage[1024];

/// @brief Sends a capture's samples after their count, with CAPTURE_FLAG_RLE (I18): an encoding byte, then the
/// samples as runs if that is fewer bytes, otherwise as they are (LogicAnalyzer_Structs.h). The runs are counted
/// first, so that their length can be sent before them, and then sent as they are found again
/// @param buffer The capture buffer GetBuffer returned
/// @param first Byte index of the first sample
/// @param length Bytes of samples, from first, wrapping at the end of the buffer
/// @param bytesPerSample 1, 2 or 4, as the capture mode's
static void sendSamplesRunLength(uint8_t* buffer, uint32_t first, uint32_t length, uint32_t bytesPerSample)
{
    uint32_t count = length / bytesPerSample;
    uint32_t encoded = 0;
    uint32_t pos = first;

    for(uint32_t done = 0; done < count && encoded < length; )
    {
        uint32_t run = runLength(buffer, pos, count - done, bytesPerSample);
        encoded += bytesPerSample + varintLength(run - 1);
        done += run;
        pos = (pos + run * bytesPerSample) % CAPTURE_BUFFER_SIZE;
    }

    uint8_t encoding = encoded < length ? SAMPLE_ENCODING_RLE : SAMPLE_ENCODING_RAW;
    cdc_transfer(&encoding, 1);

    if(encoding == SAMPLE_ENCODING_RAW)
    {
        if(first + length > CAPTURE_BUFFER_SIZE)
        {
            cdc_transfer(buffer + first, CAPTURE_BUFFER_SIZE - first);
            cdc_transfer(buffer, (first + length) - CAPTURE_BUFFER_SIZE);
        }
        else
            cdc_transfer(buffer + first, length);

        return;
    }

    cdc_transfer((unsigned char*)&encoded, 4);

    uint32_t staged = 0;
    pos = first;

    for(uint32_t done = 0; done < count; )
    {
        uint32_t run = runLength(buffer, pos, count - done, bytesPerSample);
        uint32_t value = ringSample(buffer, pos, bytesPerSample);

        //A run takes at most 4 + 5 bytes
        if(staged > sizeof(runStage) - 9)
        {
            cdc_transfer(runStage, staged);
            staged = 0;
        }

        for(uint32_t b = 0; b < bytesPerSample; b++)
            runStage[staged++] = (uint8_t)(value >> (8 * b));

        uint32_t more = run - 1;

        while(more >= 0x80)
        {
            runStage[staged++] = (uint8_t)(more | 0x80);
            more >>= 7;
        }

        runStage[staged++] = (uint8_t)more;

        done += run;
        pos = (pos + run * bytesPerSample) % CAPTURE_BUFFER_SIZE;
    }

    if(staged)
        cdc_transfer(runStage, staged);
}

/// @brief Blinks the LED while a CMD_BREADBOX_CAPTURE capture is armed, as upstream's loop does with
/// its sleeps: off for a second, then on for a second (I9). The LED is set only when that changes:
/// on Pico W builds each setting is a call to the WiFi chip
static void setArmedLed()
{
    int on = (int)((absolute_time_diff_us(armStart, get_absolute_time()) / 1000000) & 1);

    if(on == armedLedState)
        return;

    if(on)
    {
        LED_ON();
    }
    else
    {
        LED_OFF();
    }

    armedLedState = on;
}

/// @brief Ends a CMD_BREADBOX_CAPTURE capture whose timeout expired (I12): the reply has the usual
/// shape, with no samples and no stamps, and its status block says why
static void sendTimedOutCapture()
{
    uint32_t noSamples = 0;
    uint8_t noStamps = 0;

    cdc_transfer((unsigned char*)&noSamples, 4);
    cdc_transfer(&noStamps, 1);
    sendStatusBlock(NULL, 0, 0, 0, 0, STATUS_FLAG_TIMEOUT);
}

/// @brief Processes data received from the host application
/// @param data The received data
/// @param length Length of the data
/// @param fromWiFi If true the message comes from a WiFi connection
void processData(uint8_t* data, uint length, bool fromWiFi)
{
    for(uint pos = 0; pos < length; pos++)
    {
        //The host escapes every 0x55 inside a frame, so a raw 0x55 is either the end of a frame
        //(after its 0xAA) or the start of a new one. Treat any other 0x55 as a start, so that
        //whatever came before it (the rest of a frame whose first byte an armed capture took as
        //its cancel, or a truncated frame) cannot make the parser miss the frame it begins (F26).
        if(data[pos] == 0x55 && bufferPos > 0 && messageBuffer[bufferPos - 1] != 0xAA)
            bufferPos = 0;

        //Store char in buffer and increment position
        messageBuffer[bufferPos++] = data[pos];
        
        //If we have stored the first byte and it is not 0x55 restart reception
        if(bufferPos == 1 && messageBuffer[0] != 0x55)
            bufferPos = 0;
        else if(bufferPos == 2 && messageBuffer[1] != 0xAA) //If we have stored the second byte and it is not 0xAA restart reception
            bufferPos = 0;
        else if(bufferPos >= sizeof(messageBuffer)) //Have we overflowed the buffer? then inform to the host and restart reception
        {
            sendResponse("ERR_MSG_OVERFLOW\n", fromWiFi);
            bufferPos = 0;
        }
        else if(bufferPos > 2) //Try to parse the data
        {
            if(messageBuffer[bufferPos - 2] == 0xAA && messageBuffer[bufferPos - 1] == 0x55) //Do we have the stop condition?
            {

                //Yes, unescape the buffer in place. frameLength is then the length of the unescaped
                //frame (start, command, data, stop), which is what the commands' length checks need.
                //An escape character must be followed by a byte that is not part of the stop
                //condition; otherwise the frame is malformed.
                int dest = 0;
                bool malformed = false;

                for(int src = 0; src < bufferPos; src++)
                {
                    if(messageBuffer[src] == 0xF0)
                    {
                        if(src + 1 >= bufferPos - 2)
                        {
                            malformed = true;
                            break;
                        }

                        messageBuffer[dest] = messageBuffer[src + 1] ^ 0xF0;
                        src++;
                    }
                    else
                        messageBuffer[dest] = messageBuffer[src];

                    dest++;
                }

                int frameLength = dest;

                //Too short to hold a command (55 AA AA 55, or 55 AA 55), or a broken escape?
                if(malformed || frameLength < 5)
                {
                    sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                    bufferPos = 0;
                    continue;
                }

                switch(messageBuffer[2]) //Check the command we received
                {

                    case 0: //ID request

                        if(frameLength != 5) //Malformed message?
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                        else
                        {
                            sendResponse("LOGIC_ANALYZER_"BOARD_NAME"_"FIRMWARE_NAME"_"FIRMWARE_VERSION"\n", fromWiFi);

                            char msg[64];

                            //At the system clock now running: upstream's constants at the nominal clock (I15)
                            sprintf(msg, "FREQ:%lu\n", (unsigned long)scaledRate(MAX_FREQ));
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "BLASTFREQ:%lu\n", (unsigned long)scaledRate(MAX_BLAST_FREQ));
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "BUFFER:%d\n", CAPTURE_BUFFER_SIZE);
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "CHANNELS:%d\n", MAX_CHANNELS);
                            sendResponse(msg, fromWiFi);
                        }
                        break;

                    case CMD_BREADBOX_INFO: //Breadbox extension: what the stock ID reply does not say (I10)

                        if(frameLength != 5) //Malformed message?
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                        else
                        {
                            char msg[64];
                            char serial[2 * PICO_UNIQUE_BOARD_ID_SIZE_BYTES + 1];
                            pico_get_unique_board_id_string(serial, sizeof(serial));

                            sprintf(msg, "PROTOCOL:%d\n", BREADBOX_PROTOCOL_VERSION);
                            sendResponse(msg, fromWiFi);
                            //The firmware's own version, and which sources it was built from
                            sendResponse("FIRMWARE:" FIRMWARE_VERSION_NUMBER "\nBUILD:" FIRMWARE_BUILD "\n", fromWiFi);
                            sprintf(msg, "SYSCLK:%lu\n", (unsigned long)clock_get_hz(clk_sys));
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "SYSCLK_MIN:%lu\n", (unsigned long)MIN_SYS_CLOCK_KHZ * 1000);
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "SYSCLK_MAX:%lu\n", (unsigned long)NOMINAL_SYS_CLOCK_KHZ * 1000);
                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "SERIAL:%s\n", serial);
                            sendResponse(msg, fromWiFi);

                            int16_t temperature = readTemperatureCentiC();

                            if(temperature != INT16_MIN)
                            {
                                int magnitude = temperature < 0 ? -temperature : temperature;
                                sprintf(msg, "TEMP:%s%d.%02d\n", temperature < 0 ? "-" : "", magnitude / 100, magnitude % 100);
                                sendResponse(msg, fromWiFi);
                            }

                            //The chip's stepping (U11). The chip revision is SYSINFO's; the ROM version also tells an A3
                            //from an A4, which have the same revision: RP2350 2 = A2, 3 = A3, 4 = A4; RP2040 1 = B0,
                            //2 = B1, 3 = B2
                            #if defined (BUILD_PICO_2)
                                sprintf(msg, "CHIP:RP2350\nCHIP_REVISION:%d\n", rp2350_chip_version());
                            #else
                                sprintf(msg, "CHIP:RP2040\nCHIP_REVISION:%d\n", rp2040_chip_version());
                            #endif

                            sendResponse(msg, fromWiFi);
                            sprintf(msg, "ROM_VERSION:%d\n", rp2040_rom_version());
                            sendResponse(msg, fromWiFi);

                            sendResponse("END\n", fromWiFi);
                        }
                        break;

                    case CMD_BREADBOX_SET_CLOCK: //Breadbox extension: the system clock, so that the sample grid can walk (I15)

                        if(frameLength != 5 + 4) //Malformed message?
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                        else
                        {
                            //Boards with the CYW43 clock its SPI from the system clock, divided once at start
                            #if defined (BUILD_PICO_W) || defined (BUILD_PICO_W_WIFI) || defined (USE_CYGW_WIFI)
                                sendResponse("ERR_CLOCK\n", fromWiFi);
                            #else
                                uint32_t khz = messageBuffer[3] | (messageBuffer[4] << 8) | (messageBuffer[5] << 16) | ((uint32_t)messageBuffer[6] << 24);

                                if(setSystemClockKhz(khz))
                                {
                                    char msg[32];
                                    sprintf(msg, "CLOCK:%lu\n", (unsigned long)clock_get_hz(clk_sys));
                                    sendResponse(msg, fromWiFi);
                                }
                                else
                                    sendResponse("ERR_CLOCK\n", fromWiFi);
                            #endif
                        }
                        break;

                    case CMD_BREADBOX_CAPTURE: //Breadbox extension: a capture whose data ends with a STATUS_BLOCK (I10)
                    case 1: //Capture request
                    {
                        bool withStatus = messageBuffer[2] == CMD_BREADBOX_CAPTURE;
                        uint32_t requestTimeoutMs = 0;
                        uint32_t requestFlags = 0;

                        //Not while one runs: a second request in the same WiFi chunk as the first was processed with
                        //the first running, and set up the PIO and DMA again under it (F23)
                        if(capturing)
                        {
                            sendResponse("CAPTURE_ERROR\n", fromWiFi);
                            break;
                        }

                        //The request must be exactly one CAPTURE_REQUEST (F31): a shorter frame would
                        //take its missing fields from the previous message. CMD_BREADBOX_CAPTURE's may be
                        //followed by CAPTURE_OPTIONS of the length they give (I12)
                        if(withStatus && frameLength > 5 + sizeof(CAPTURE_REQUEST))
                        {
                            uint32_t optionsLength = frameLength - 5 - sizeof(CAPTURE_REQUEST);
                            uint8_t* optionsData = &messageBuffer[3 + sizeof(CAPTURE_REQUEST)];
                            uint16_t declaredLength = optionsData[0] | (optionsData[1] << 8);

                            if(optionsLength < CAPTURE_OPTIONS_MIN_LENGTH || declaredLength != optionsLength)
                            {
                                sendResponse("CAPTURE_ERROR\n", fromWiFi);
                                break;
                            }

                            //Version 2's 8 bytes leave the later fields 0; a later version's extra bytes are not read
                            CAPTURE_OPTIONS options;
                            memset(&options, 0, sizeof(options));
                            memcpy(&options, optionsData, optionsLength < sizeof(options) ? optionsLength : sizeof(options));
                            requestTimeoutMs = options.timeoutMs;
                            requestFlags = options.flags;
                        }
                        else if(frameLength != 5 + sizeof(CAPTURE_REQUEST))
                        {
                            sendResponse("CAPTURE_ERROR\n", fromWiFi);
                            break;
                        }

                        //Only the USB path sends the status block: no WiFi build is made or tested here
                        if(withStatus && fromWiFi)
                        {
                            sendResponse("ERR_UNSUPPORTED\n", fromWiFi);
                            break;
                        }

                        //Copy the request out of the buffer: at &messageBuffer[3] its 16- and 32-bit
                        //fields are misaligned (F33)
                        CAPTURE_REQUEST request;
                        memcpy(&request, &messageBuffer[3], sizeof(request));
                        CAPTURE_REQUEST* req = &request;

                        bool started = false;

                        //Finding the trigger in the samples (I21) looks back from a single trigger: not with bursts,
                        //nor with Blast, which has no samples before its trigger
                        bool findTrigger = (requestFlags & CAPTURE_FLAG_FIND_TRIGGER) != 0;

                        if(findTrigger && !(requestFlags & CAPTURE_FLAG_HISTORY) && (req->triggerType == 3 || req->loopCount != 0))
                        {
                            sendResponse("CAPTURE_ERROR\n", fromWiFi);
                            break;
                        }

                        SetFindTrigger(findTrigger);

                        //An edge for each burst (U1) is an Edge capture's: no other has bursts
                        bool burstEdges = (requestFlags & CAPTURE_FLAG_BURST_EDGES) != 0;

                        if(burstEdges && ((requestFlags & CAPTURE_FLAG_HISTORY) || req->triggerType != 0))
                        {
                            sendResponse("CAPTURE_ERROR\n", fromWiFi);
                            break;
                        }

                        #ifdef SUPPORTS_COMPLEX_TRIGGER

                            //A history capture (I16): the request's Edge, Complex or Fast trigger, every sample from arming
                            if(requestFlags & CAPTURE_FLAG_HISTORY)
                            {
                                if(req->triggerType == 0)
                                    started = StartCaptureHistory(req->frequency, req->preSamples, req->postSamples, (uint8_t*)&req->channels, req->channelCount, HISTORY_TRIGGER_EDGE, req->trigger, 1, req->inverted, req->captureMode);
                                else if(req->triggerType == 1 || req->triggerType == 2)
                                    started = StartCaptureHistory(req->frequency, req->preSamples, req->postSamples, (uint8_t*)&req->channels, req->channelCount, req->triggerType == 1 ? HISTORY_TRIGGER_COMPLEX : HISTORY_TRIGGER_FAST, req->trigger, req->count, req->triggerValue, req->captureMode);
                            }
                            else if(req->triggerType == 1) //Start complex trigger capture
                                started = StartCaptureComplex(req->frequency, req->preSamples, req->postSamples, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->count, req->triggerValue, req->captureMode);
                            else if(req->triggerType == 2) //start fast trigger capture
                                started = StartCaptureFast(req->frequency, req->preSamples, req->postSamples, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->count, req->triggerValue, req->captureMode);
                            else if(req->triggerType == 3)
                                started = StartCaptureBlast(req->frequency, req->postSamples, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->inverted, req->captureMode);
                            else if(req->triggerType == 0) //Start simple trigger capture
                                started = StartCaptureSimple(req->frequency, req->preSamples, req->postSamples, req->loopCount, req->measure, burstEdges, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->inverted, req->captureMode);

                        #else

                            //History captures need the trigger pins GPIO0 and GPIO1, as Complex and Fast do (I16)
                            if((requestFlags & CAPTURE_FLAG_HISTORY) || req->triggerType == 1 || req->triggerType == 2)
                            {
                                sendResponse("CAPTURE_ERROR\n", fromWiFi);
                                break;
                            }
                            else if(req->triggerType == 3)
                                started = StartCaptureBlast(req->frequency, req->postSamples, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->inverted, req->captureMode);
                            else if(req->triggerType == 0) //Start simple trigger capture
                                started = StartCaptureSimple(req->frequency, req->preSamples, req->postSamples, req->loopCount, req->measure, burstEdges, (uint8_t*)&req->channels, req->channelCount, req->trigger, req->inverted, req->captureMode);

                        #endif

                        if(started) //If started successfully inform to the host
                        {
                            captureFromUSB = !fromWiFi;
                            captureWithStatus = withStatus;
                            captureRunLength = withStatus && (requestFlags & CAPTURE_FLAG_RLE) != 0;
                            captureWideStamps = withStatus && (requestFlags & CAPTURE_FLAG_WIDE_STAMPS) != 0;
                            captureTimeoutMs = requestTimeoutMs;
                            captureDeadline = make_timeout_time_ms(requestTimeoutMs);
                            armStart = get_absolute_time();
                            armedLedState = -1;
                            sendResponse("CAPTURE_STARTED\n", fromWiFi);
                            capturing = true;
                        }
                        else
                            sendResponse("CAPTURE_ERROR\n", fromWiFi); //Else notify the error (an unknown trigger type included)

                        break;
                    }
                    
                    #ifdef USE_CYGW_WIFI

                    case 2: //Update WiFi settings

                        //Only from USB: there is no authentication, so any client on the LAN could move the device
                        //to a network of its choosing (F24). And exactly one WIFI_SETTINGS_REQUEST: a shorter frame
                        //took its missing fields from the previous message (F31)
                        if(fromWiFi || frameLength != 5 + sizeof(WIFI_SETTINGS_REQUEST))
                        {
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                            break;
                        }

                        wReq = (WIFI_SETTINGS_REQUEST*)&messageBuffer[3];

                        //Port 0 would bind an ephemeral port (F32)
                        if(wReq->port == 0)
                        {
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                            break;
                        }

                        //Zeroed, so that the checksum is summed from 0 as the validator sums it; it was summed into
                        //whatever the stack held, and could fail to validate after SETTINGS_SAVED (F29)
                        WIFI_SETTINGS settings;
                        memset(&settings, 0, sizeof(settings));
                        memcpy(settings.apName, wReq->apName, 33);
                        memcpy(settings.passwd, wReq->passwd, 64);
                        memcpy(settings.ipAddress, wReq->ipAddress, 16);
                        settings.port = wReq->port;

                        //Each string ends within its field: a 64-character key ran on into the address (F32)
                        settings.apName[32] = 0;
                        settings.passwd[63] = 0;
                        settings.ipAddress[15] = 0;

                        for(int buc = 0; buc < 33; buc++)
                            settings.checksum += settings.apName[buc];

                        for(int buc = 0; buc < 64; buc++)
                            settings.checksum += settings.passwd[buc];

                        for(int buc = 0; buc < 16; buc++)
                            settings.checksum += settings.ipAddress[buc];

                        settings.checksum += settings.port;

                        settings.checksum += 0x0f0f;

                        storeSettings(&settings);

                        wifiSettings = settings;

                        //The reply first, then the WiFi core told: it drops its client on CONFIG_RECEIVED (F28)
                        sendResponse("SETTINGS_SAVED\n", fromWiFi);

                        EVENT_FROM_FRONTEND evt;
                        evt.event = CONFIG_RECEIVED;
                        event_push(&frontendToWifi, &evt);

                        break;

                    case 3: //Read power status

                        if(!fromWiFi)
                            sendResponse("ERR_UNSUPPORTED\n", fromWiFi);
                        else 
                        {
                            EVENT_FROM_FRONTEND powerEvent;
                            powerEvent.event = GET_POWER_STATUS;
                            event_push(&frontendToWifi, &powerEvent);
                        }
                        
                        break;

                    #else

                    case 2:
                    case 3:

                        sendResponse("ERR_UNSUPPORTED\n", fromWiFi);
                        break;

                    #endif

                    //Commands 4, 5 and 6 carry no data (F31)
                    case 4:

                        //Only from USB: any LAN client could otherwise take the device off the network into its
                        //bootloader, until it is power-cycled (F25)
                        if(frameLength != 5 || fromWiFi)
                        {
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                            break;
                        }

                        sendResponse("RESTARTING_BOOTLOADER\n", fromWiFi);
                        sleep_ms(1000);
                        reset_usb_boot(0, 0);
                        break;

                    case 5:

                        if(frameLength != 5)
                        {
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                            break;
                        }

                        blink = true;
                        blinkCount = 0;
                        sendResponse("BLINKON\n", fromWiFi);
                        break;

                    case 6:

                        if(frameLength != 5)
                        {
                            sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi);
                            break;
                        }

                        blink = false;
                        blinkCount = 0;
                        sendResponse("BLINKOFF\n", fromWiFi);
                        LED_ON();
                        break;

                    default:

                        sendResponse("ERR_UNKNOWN_MSG\n", fromWiFi); //Unknown message
                        break;

                }

                bufferPos = 0; //Reset buffer position
            }
        }

    }

    //PROTOCOL EXPLAINED:
    //
    //The protocol is very basic, it receives binary frames and sends strings terminated by a line feed ('\n'); a capture's
    //samples, timestamps and (for CMD_BREADBOX_CAPTURE) STATUS_BLOCK follow its string reply as binary data.
    //
    //Each binary frame has a start and an end condition, being these two secuences of two bytes:
    // start condition: 0x55 0xAA
    // stop condition: 0xAA 0x55
    //
    //This kind of framing can cause problems if the packets contain the frame condition bytes, there needs to be implemented
    //a scape character to avoid this.The char 0xF0 is used as escape character. Escaping is done by XOR'ing the scape character 
    //with the scaped char. For example, if we need to send 0xAA we would send { 0xF0, 0x5A }, which is 0xAA XOR 0xF0 = 0x5A. 
    //In case of sending the scape char we would send { 0xF0, 0x00 }.
    //
    //Inside each frame we have a command byte and additional data. Based on the command a binary struct will be deserialized
    //from the buffer. The commands: 0 ID request, 1 capture request (a CAPTURE_REQUEST), 2 WiFi settings (a
    //WIFI_SETTINGS_REQUEST; USB only), 3 power status (WiFi builds, from WiFi), 4 enter the bootloader (USB only), 5 and 6
    //blink the LED on and off, and the Breadbox extension CMD_BREADBOX_CAPTURE (LogicAnalyzer_Structs.h). Only the capture
    //requests and the WiFi settings carry data.
}

/// @brief Receive and process USB data from the host application
/// @param skipProcessing If true the received data is not processed (used for cleanup)
/// @return True if anything is received, false if not
bool processUSBInput(bool skipProcessing)
{
    //Cleared before each byte of a command, not when a capture starts: a host that closes the port once its request has
    //been read, but before the capture runs, has left too, and the armed loop must see it
    if(!skipProcessing)
    {
        usbHostLeft = false;

        //Drop what the last host left of a frame. If only its final 0x55 was missing, the 0x55 that begins this host's
        //first frame would complete it
        if(usbHostArrived)
        {
            usbHostArrived = false;
            bufferPos = 0;
        }
    }

    //Try to get char
    uint data = getchar_timeout_us(0);

    //Timeout? Then leave
    if(data == PICO_ERROR_TIMEOUT)
        return false;

    uint8_t filteredData = (uint8_t)data;

    if(!skipProcessing)
        processData(&filteredData, 1, false);

    return true;

}

#ifdef USE_CYGW_WIFI

/// @brief Purges any pending data in the USB input
void purgeUSBData()
{
    while(getchar_timeout_us(0) != PICO_ERROR_TIMEOUT);
}

/// @brief Send a string response with the power status
/// @param status Status received from the WiFi core
void sendPowerStatus(POWER_STATUS* status)
{
    char buffer[32];
    memset(buffer, 0, 32);
    int len = sprintf(buffer, "%.2f", status->vsysVoltage);
    buffer[len++] = '_';
    buffer[len++] = status->vbusConnected ? '1' : '0';
    buffer[len] = '\n';
    sendResponse(buffer, true);
}

/// @brief Callback for the WiFi event queue
/// @param event Received event
void wifiEvent(void* event)
{
    EVENT_FROM_WIFI* wEvent = (EVENT_FROM_WIFI*)event;

    switch(wEvent->event)
    {
        case CYW_READY:
            cywReady = true;
            break;
        case CONNECTED:
            usbDisabled = true;
            //disableUSB();
            break;
        case DISCONNECTED:
            usbDisabled = false;
            purgeUSBData();
            //enableUSB();
            break;
        case DATA_RECEIVED:
            if(skipWiFiData)
                dataFromWiFi = true;
            else
                processData(wEvent->data, wEvent->dataLength, true);
            break;
        case POWER_STATUS_DATA:
            {
                POWER_STATUS status;
                memcpy(&status, wEvent->data, sizeof(POWER_STATUS));
                sendPowerStatus(&status);
            }
            break;
    }
}

/// @brief Receives and processes input from the host application (when connected through WiFi)
/// @param skipProcessing /// @param skipProcessing If true the received data is not processed (used for cleanup)
/// @return True if anything is received, false if not
bool processWiFiInput(bool skipProcessing)
{
    bool res = event_has_events(&wifiToFrontend);

    if(skipProcessing)
    {
        skipWiFiData = true;
        dataFromWiFi = false;
    }

    event_process_queue(&wifiToFrontend, &wifiEventBuffer, 8);

    skipWiFiData = false;    
    
    return dataFromWiFi;
}

/// @brief Queues a capture's data for the WiFi core without blocking on it (F83). The WiFi core can be waiting to
/// push an event to this core, so while its queue is full this core takes that core's events, without acting on
/// received data, as during a capture
/// @param evt The SEND_DATA event
/// @return False once the client has gone (DISCONNECTED), so that the rest of the data is not queued
bool queueWiFiSend(EVENT_FROM_FRONTEND* evt)
{
    while(usbDisabled && !event_try_push(&frontendToWifi, evt))
        processWiFiInput(true);

    return usbDisabled;
}

#endif

/// @brief Process input data from the host application if it is available
void processInput()
{
    #ifdef USE_CYGW_WIFI
        if(!usbDisabled)
            processUSBInput(false);

        processWiFiInput(false);
    #else
        processUSBInput(false);
    #endif
}

/// @brief Processes input data from the host application to check if there is any cancel capture request
/// @return True if there was input data
bool processCancel()
{
    #ifdef USE_CYGW_WIFI
        //Only the transport that asked for the capture cancels it, and USB is read even if a WiFi client has connected
        //since: that set usbDisabled, and the USB host's cancel was never read (F27). The WiFi core's events are taken
        //either way
        bool usbCancel = captureFromUSB && processUSBInput(true);
        bool wifiCancel = processWiFiInput(true);

        return usbCancel || (!captureFromUSB && wifiCancel);
    #else
        return processUSBInput(true);
    #endif
}

/// @brief Main app loop
/// @return Exit code
int main()
{
    #if defined (TURBO_MODE)

        vreg_disable_voltage_limit();
        vreg_set_voltage(VREG_VOLTAGE_1_30);
        //Time for the raised voltage to settle: with 1 ms, some boards did not start (U3; upstream's 6.5 waits as long)
        sleep_ms(100);
        
        //Overclock Powerrrr!
        set_sys_clock_khz(NOMINAL_SYS_CLOCK_KHZ, true);

    #else

        //The RP2040 is rated for 200 MHz at 1.15 V, and the regulator starts at 1.10 V; the RP2350's 200 MHz is past
        //its 150 MHz rating, and gets the same margin. Raised before the clock, as Turbo does (F30)
        vreg_set_voltage(VREG_VOLTAGE_1_15);
        sleep_ms(1);

        set_sys_clock_khz(NOMINAL_SYS_CLOCK_KHZ, true);

    #endif

    //Enable systick using CPU clock
    systick_hw->csr = 0x05;

    pico_unique_board_id_t id;
    pico_get_unique_board_id(&id);

    uint16_t delay = 0;

    for(int buc = 0; buc < PICO_UNIQUE_BOARD_ID_SIZE_BYTES; buc++)
        delay += id.id[buc];

    delay = (delay & 0x3ff) + ((delay & 0xFC00) >> 6);

    sleep_ms(delay);

    //Initialize USB stdio
    stdio_init_all();

    #if defined (BUILD_PICO_W)
        cywLedReady = cyw43_arch_init() == 0;
    #elif defined (BUILD_PICO_W_WIFI)
        event_machine_init(&wifiToFrontend, wifiEvent, sizeof(EVENT_FROM_WIFI), 8);
            multicore_launch_core1(runWiFiCore);
            while(!cywReady)
                event_process_queue(&wifiToFrontend, &wifiEventBuffer, 1);
    #endif

    //A bit of delay, if the program tries to send data before Windows has identified the device it may crash
    sleep_ms(1000);

    //Clear message buffer
    memset(messageBuffer, 0, 128);

    //Configure led
    INIT_LED();
    LED_ON();

    while(1)
    {
        //Are we capturing?
        if(capturing)
        {
            #ifdef SUPPORTS_COMPLEX_TRIGGER
            //A history capture's watchdog (I16)
            CaptureKeepAlive();
            #endif

            //Has the USB host that asked for the capture left as it finished? Then its data is for nobody
            if(!IsCapturing() && captureFromUSB && usbHostLeft)
            {
                capturing = false;
                LED_ON();
            }
            //Is the PIO units still working?
            else if(!IsCapturing())
            {
                //Retrieve the capture buffer and get info about it.
                uint32_t length, first;
                CHANNEL_MODE mode;
                uint8_t* buffer = GetBuffer(&length, &first, &mode);

                uint8_t stampsLength;
                volatile uint32_t* timestamps = GetTimestamps(&stampsLength);

                //Send the data to the host
                uint8_t* lengthPointer = (uint8_t*)&length;

                //Send capture length
                if(!captureWithStatus)
                    sleep_ms(100);

                #ifdef USE_CYGW_WIFI

                    //To the transport that asked for the capture, not to whichever is connected now: a WiFi client
                    //connecting during a USB capture took its data (F27)
                    bool wifiUp = !captureFromUSB;

                    if(!captureFromUSB)
                    {
                        EVENT_FROM_FRONTEND evt;
                        evt.event = SEND_DATA;
                        evt.dataLength = 4;
                        memcpy(evt.data, lengthPointer, 4);
                        wifiUp = queueWiFiSend(&evt);
                    }
                    else
                        cdc_transfer(lengthPointer, 4);

                #else
                    cdc_transfer(lengthPointer, 4);
                #endif

                //Upstream's pauses are kept for stock captures only, whose hosts' timing they may suit (I9)
                if(!captureWithStatus)
                    sleep_ms(100);

                uint32_t sampleCount = length;

                //Tanslate sample numbers to byte indexes, makes easier to send data
                switch(mode)
                {
                    case MODE_16_CHANNEL:
                        length *= 2;
                        first *= 2;
                        break;
                    case MODE_24_CHANNEL:
                        length *= 4;
                        first *= 4;
                        break;
                }

                #ifdef USE_CYGW_WIFI

                    //Send the samples, while the client is there (F83)
                    if(!captureFromUSB)
                    {
                        EVENT_FROM_FRONTEND evt;
                        evt.event = SEND_DATA;

                        int pos = 0;
                        int filledData;
                        while(pos < length && wifiUp)
                        {
                            filledData = 0;
                            while(pos < length && filledData < 32)
                            {
                                evt.data[filledData] = buffer[first++];

                                if(first >= CAPTURE_BUFFER_SIZE)
                                    first = 0;

                                pos++;
                                filledData++;
                            }

                            evt.dataLength = filledData;
                            wifiUp = queueWiFiSend(&evt);
                        }

                        evt.data[0] = stampsLength;
                        evt.dataLength = 1;

                        if(wifiUp)
                            wifiUp = queueWiFiSend(&evt);

                        for(int buc = 0; buc < stampsLength && wifiUp; buc++)
                        {
                            *((uint32_t*)evt.data) = timestamps[buc];
                            evt.dataLength = 4;
                            wifiUp = queueWiFiSend(&evt);
                        }
                    }
                    else
                    {
                        //Run-length encoded if the host asked, and there are samples (I18)
                        if(captureRunLength && length)
                            sendSamplesRunLength(buffer, first, length, length / sampleCount);
                        else if(first + length > CAPTURE_BUFFER_SIZE)
                        {
                            cdc_transfer(buffer + first, CAPTURE_BUFFER_SIZE - first);
                            cdc_transfer(buffer, (first + length) - CAPTURE_BUFFER_SIZE);
                        }
                        else
                            cdc_transfer(buffer + first, length);

                        cdc_transfer(&stampsLength, 1);
                        sendStamps(timestamps, stampsLength);

                        if(captureWithStatus)
                            sendStatusBlock(buffer, first, length, sampleCount, stampsLength, 0);
                    }
                #else

                    //Run-length encoded if the host asked, and there are samples (I18)
                    if(captureRunLength && length)
                        sendSamplesRunLength(buffer, first, length, length / sampleCount);
                    else if(first + length > CAPTURE_BUFFER_SIZE)
                    {
                        cdc_transfer(buffer + first, CAPTURE_BUFFER_SIZE - first);
                        cdc_transfer(buffer, (first + length) - CAPTURE_BUFFER_SIZE);
                    }
                    else
                        cdc_transfer(buffer + first, length);

                    cdc_transfer(&stampsLength, 1);
                    sendStamps(timestamps, stampsLength);

                    if(captureWithStatus)
                        sendStatusBlock(buffer, first, length, sampleCount, stampsLength, 0);

                #endif
                //Done! The LED is on again when idle: a CMD_BREADBOX_CAPTURE capture's blinking may have left it off
                capturing = false;
                LED_ON();
            }
            else
            {
                //A CMD_BREADBOX_CAPTURE capture is polled continuously, so that its end, its timeout and
                //a cancel are noticed at once (I9), and the LED blinks by the clock. A stock capture
                //keeps upstream's loop, with a second's sleep between checks: upstream's driver reads
                //the text and binary replies through separate readers (F60), and could misread data
                //that followed CAPTURE_STARTED at once
                if(captureWithStatus)
                {
                    sleep_us(50);
                    setArmedLed();
                }
                else
                {
                    LED_OFF();
                    sleep_ms(1000);
                }

                //Has the USB host that started the capture closed the port (or died)? Then cancel
                //without reading any input: what is waiting is the next host's first frame, whose
                //leading 0x55 processCancel would otherwise consume as the cancel (F26, I6).
                if(captureFromUSB && usbHostLeft)
                {
                    StopCapture();
                    capturing = false;
                    LED_ON();
                }
                //Has the timeout of a CMD_BREADBOX_CAPTURE capture expired (I12)? Then stop the capture,
                //triggered or not, and tell the host it has no samples, unless it finished meanwhile:
                //then the next pass sends its data
                else if(captureTimeoutMs && time_reached(captureDeadline))
                {
                    if(StopCapture())
                    {
                        capturing = false;
                        sendTimedOutCapture();
                    }

                    LED_ON();
                }
                //Check for cancel request
                else if(processCancel())
                {
                    //Stop capture
                    StopCapture();
                    capturing = false;

                    //A Breadbox host is told at once that the board is idle again, rather than waiting (I9)
                    if(captureWithStatus)
                        sendResponse("CAPTURE_CANCELLED\n", false);

                    LED_ON();
                }
                else
                {
                    if(!captureWithStatus)
                        LED_ON();

                    #ifdef SUPPORTS_COMPLEX_TRIGGER
                    check_fast_interrupt();
                    #endif

                    if(!captureWithStatus)
                        sleep_ms(1000);
                }
            }
        }
        else
        {
            if(blink)
            {
                if(blinkCount++ == 200000)
                {
                    LED_OFF();
                }
                else if(blinkCount == 400000)
                {
                    LED_ON();
                    blinkCount = 0;
                }
            }

            //The USB host has closed the port: the next one finds the nominal clock (I15)
            if(clockRevertPending)
            {
                clockRevertPending = false;
                setSystemClockKhz(0);
            }

            processInput(); //Read incomming data
        }
    }

    return 0;
}