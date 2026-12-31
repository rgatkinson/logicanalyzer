#include "LogicAnalyzer_Board_Settings.h"
#include "LogicAnalyzer_Capture.h"
#include "LogicAnalyzer_CaptureTail.h"
#include "hardware/gpio.h"
#include "hardware/dma.h"
#include "hardware/irq.h"
#include "hardware/clocks.h"
#include "string.h"
#include "hardware/sync.h"
#include "hardware/exception.h"
#include "hardware/structs/syscfg.h"
#include "hardware/structs/systick.h"
#include "hardware/structs/scb.h"
#include "hardware/structs/bus_ctrl.h"
#include "hardware/watchdog.h"
#include "LogicAnalyzer.pio.h"

//Static variables for the PIO programs
static PIO capturePIO;
static PIO triggerPIO;

static uint sm_Capture;
static uint captureOffset;

static uint sm_Trigger;
static uint triggerOffset;

//Static variables for DMA channels
static uint32_t dmaPingPong0;
static uint32_t dmaPingPong1;
static uint32_t transferCount;

//Static information of the last capture
static uint8_t lastCapturePins[24];         //List of captured pins
static uint8_t lastCapturePinCount;         //Count of captured pins
static uint32_t lastTriggerCapture;         //Moment where the trigger happened inside the circular pre buffer
static uint32_t lastPreSize;                //Pre-trigger buffer size
static uint32_t lastPostSize;               //Post-trigger buffer size
static uint32_t lastLoopCount;              //Number of loops
static bool lastTriggerPinInverted;         //The trigger pin's input was inverted (INOVER), so GetBuffer must invert its samples back (I2)
static uint8_t lastTriggerPin;
static uint32_t lastStartPosition;
static bool lastCaptureComplexFast;
static uint8_t lastCaptureType;
static uint8_t lastTriggerPinBase;
static uint32_t lastTriggerPinCount;
static uint32_t lastTail;
static bool lastTailUnknown;                //GetBuffer found no place for lastTail in the buffer, so it sent no samples (F2)
static CHANNEL_MODE lastCaptureMode = MODE_8_CHANNEL;
static OVERRUN_STATE lastCaptureOverrun;    //Whether the capture state machine stalled on a full RX FIFO, so samples were missed (I3)
static uint32_t lastClkDiv256;              //The capture state machine's clock divider, in 256ths (I10)
static uint32_t lastStartMicros;            //When the capture was started (I10)
static uint32_t lastEndMicros;              //When it ended (I10)
static volatile bool ringWrapped;           //The ring-mode DMA has written the whole buffer at least once (I10)

//Where a blast's second DMA channel discards the samples taken after the last one (I3)
static uint32_t blastDrainSink;

//A blast's overrun flag is not trusted when its state machine's clock divider, in 256ths, is below
//this (I3). Near one sample per clock the FIFO's 8 entries barely cover the hand-over to the drain
//channel, so the state machine can stall after the last sample. Measured on a Pico 2 at 400 MHz: the
//flag was set on every capture at a divider of 1, where cycle counting showed the capture itself never
//stalled, and sporadically at 1 + 1/256 and 1 + 2/256. 1 + 16/256 was chosen first; then, 2026-12-20,
//thousands of short 8-channel blasts of a 4 MHz clock showed the false flag, the samples intact, in
//about 0.3 % of captures at 1 + 17/256 and 1 + 20/256, 0.13 % at 1 + 24/256, 0.07 % at 1 + 28/256,
//none at 1 + 32/256 (8,000 captures), but 2 in 7,500 at 1 + 36/256: the rate falls with the divider
//but is not zero where a few thousand captures happen to show none. None at 1 + 40/256 (4,000),
//1 + 44/256 or 1 + 52/256 (3,000 each), nor at 1 + 64/256 (43,000). 1 + 64/256 (320 MS/s at
//400 MHz) keeps well clear of the last divider where it was seen; between it and 1 a blast's flag
//is reported unknown.
#define BLAST_OVERRUN_KNOWN_MIN_CLKDIV_256 (256 + 64)

//Static information of the current capture
static bool captureFinished;
static bool captureProcessed;

//NEW//
static volatile uint32_t loopTimestamp[256];
//Each stamp's SysTick wraps beyond the 8 bits loopTimestamp holds (loops >> 8), for CAPTURE_FLAG_WIDE_STAMPS (F64)
static volatile uint32_t loopTimestampHigh[256];
static volatile uint8_t timestampIndex;
//32 bits, so that a gap of more than 255 wraps (2^32 ticks, 10.7 s at 400 MHz) can still be told (F64)
static volatile uint32_t systickLoops;
static exception_handler_t oldNMIHandler;
static exception_handler_t oldSysTickHandler;
static bool burstsMeasured;                                 //True while the NMI and SysTick handlers are hooked for burst timestamps
static const pio_program_t* simpleCaptureProgram;           //The program StartCaptureSimple loaded, so that the cleanup removes that one

//Pin mapping, used to map the channels to the PIO program
//COMPLEX_TRIGGER_IN_PIN is added at the end of the array to support the chained mode
#if defined (BUILD_PICO)
    const uint8_t pinMap[] = {2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,26,27,28,COMPLEX_TRIGGER_IN_PIN};  
#elif defined (BUILD_PICO_2)
    const uint8_t pinMap[] = {2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,26,27,28,COMPLEX_TRIGGER_IN_PIN};  
#elif defined (BUILD_PICO_W)
    const uint8_t pinMap[] = {2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,26,27,28,COMPLEX_TRIGGER_IN_PIN};
#elif defined (BUILD_PICO_W_WIFI)
    const uint8_t pinMap[] = {2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,26,27,28,COMPLEX_TRIGGER_IN_PIN};
#elif defined (BUILD_ZERO)
    const uint8_t pinMap[] = {0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,26,27,28,29,22,23,24,25,COMPLEX_TRIGGER_IN_PIN};
#endif

//Main capture buffer, aligned at a dword boundary.
static uint8_t captureBuffer[CAPTURE_BUFFER_SIZE] __attribute__((aligned(4)));

#define CAPTURE_TYPE_SIMPLE 0
#define CAPTURE_TYPE_COMPLEX 1
#define CAPTURE_TYPE_FAST 2
#define CAPTURE_TYPE_BLAST 3
#define CAPTURE_TYPE_HISTORY 4

//The trigger's condition as the raw samples show it, so that GetBuffer can find where it began (I16, I21): a
//sample shows it when ((sample >> triggerConditionShift) & triggerConditionMask) == triggerConditionValue.
//Not known when the trigger's pins are not in the samples (below their first pin, or beyond the mode's width)
static bool triggerConditionKnown;
static uint8_t triggerConditionShift;
static uint32_t triggerConditionMask;
static uint32_t triggerConditionValue;

//An Edge, Complex or Fast capture's trigger placed where its condition began in the samples (I21,
//CAPTURE_FLAG_FIND_TRIGGER). The capture loop tests the trigger once per sample, after the trigger's own
//delay (measured 2026-12-20: about 23 ns for Complex, 14 for Fast), so the trigger sample it gives comes 0 to
//6 samples after the condition's first; GetBuffer looks back at most FIND_TRIGGER_WINDOW samples for it
static bool findTrigger;                    //Set by SetFindTrigger for the next capture
static bool lastTriggerNotFound;            //GetBuffer was asked to find the trigger, and could not
#define FIND_TRIGGER_WINDOW 32

//Returned by conditionStartBack when no sample it looked at shows the trigger's condition
#define TRIGGER_NOT_SEEN 0xFFFFFFFFu

//Sets the trigger's condition for a capture whose raw samples are modeBits wide from pin rawBase: pinCount
//pins from pinBase reading value (bit 0 the first pin's)
static void setTriggerCondition(uint8_t rawBase, uint32_t modeBits, uint8_t pinBase, uint8_t pinCount, uint32_t value)
{
    triggerConditionKnown = pinBase >= rawBase && (uint32_t)(pinBase - rawBase) + pinCount <= modeBits;
    triggerConditionShift = pinBase - rawBase;
    triggerConditionMask = (1u << pinCount) - 1;
    triggerConditionValue = value;
}

//The width in bits of a raw sample in the buffer
static inline uint32_t rawSampleBits(CHANNEL_MODE mode)
{
    return mode == MODE_8_CHANNEL ? 8 : (mode == MODE_16_CHANNEL ? 16 : 32);
}

//A raw sample of the ring, in the capture's width
static inline uint32_t rawSample(uint32_t index)
{
    if(lastCaptureMode == MODE_8_CHANNEL)
        return captureBuffer[index];
    else if(lastCaptureMode == MODE_16_CHANNEL)
        return ((uint16_t*)captureBuffer)[index];
    else
        return ((uint32_t*)captureBuffer)[index];
}

//Makes a raw sample of the ring what it was before the capture
static inline void clearRawSample(uint32_t index)
{
    if(lastCaptureMode == MODE_8_CHANNEL)
        captureBuffer[index] = 0;
    else if(lastCaptureMode == MODE_16_CHANNEL)
        ((uint16_t*)captureBuffer)[index] = 0;
    else
        ((uint32_t*)captureBuffer)[index] = 0;
}

//Does a raw sample show the trigger's condition?
static inline bool triggerConditionSeen(uint32_t sample)
{
    return ((sample >> triggerConditionShift) & triggerConditionMask) == triggerConditionValue;
}

//Looks back from the raw sample at index `sample`, at most `limit` samples, for the latest showing the trigger's
//condition, then back to where that run of samples began. Returns how many samples back that is, or
//TRIGGER_NOT_SEEN if none of them shows it; *cut is set if the run reached the limit, so that where it began was
//not seen
static uint32_t conditionStartBack(uint32_t sample, uint32_t limit, uint32_t maxSize, bool* cut)
{
    uint32_t back = 0;

    while(back < limit && !triggerConditionSeen(rawSample(sample)))
    {
        sample = sample == 0 ? maxSize - 1 : sample - 1;
        back++;
    }

    if(!triggerConditionSeen(rawSample(sample)))
        return TRIGGER_NOT_SEEN;

    while(back < limit && triggerConditionSeen(rawSample(sample == 0 ? maxSize - 1 : sample - 1)))
    {
        sample = sample == 0 ? maxSize - 1 : sample - 1;
        back++;
    }

    *cut = back == limit && triggerConditionSeen(rawSample(sample == 0 ? maxSize - 1 : sample - 1));
    return back;
}

void SetFindTrigger(bool find)
{
    findTrigger = find;
    lastTriggerNotFound = false;
}

//Places an Edge, Complex or Fast capture's trigger where its condition began (I21), its samples ending at tail
//in a ring of maxSize: returns the new tail, the window moved back by as many samples as the condition began
//before the capture loop's trigger sample; or tail unchanged, with lastTriggerNotFound set, if the samples do
//not show where it began
static uint32_t placeFoundTrigger(uint32_t tail, uint32_t maxSize)
{
    lastTriggerNotFound = true;

    uint32_t written = ringWrapped ? maxSize : tail + 1;

    if(!triggerConditionKnown || written < lastPostSize)
        return tail;

    //The capture loop's trigger sample is the first of the post-trigger samples; the samples before it that
    //were written are where the condition can have begun
    uint32_t trigger = (tail + maxSize - (lastPostSize - 1)) % maxSize;
    uint32_t before = written - lastPostSize;
    uint32_t limit = before < FIND_TRIGGER_WINDOW ? before : FIND_TRIGGER_WINDOW;

    //Once the ring has wrapped, the window can move back only as far as the ring holds samples beyond it: the
    //sample before its oldest is its newest
    uint32_t total = lastPreSize + lastPostSize;

    if(ringWrapped && maxSize - total < limit)
        limit = maxSize - total;

    bool cut = false;
    uint32_t back = conditionStartBack(trigger, limit, maxSize, &cut);

    if(back == TRIGGER_NOT_SEEN || cut)
        return tail;

    lastTriggerNotFound = false;

    //The samples now after the window. If the ring has not wrapped and the window is all of it, or nearly, they are also the
    //window's first, where no sample was taken: make them fill, as memset left the rest
    if(!ringWrapped)
        for(uint32_t i = 0; i < back; i++)
            clearRawSample((tail + maxSize - i) % maxSize);

    return (tail + maxSize - back) % maxSize;
}

#ifdef SUPPORTS_COMPLEX_TRIGGER

//A history capture (I16). After the trigger interrupt the CPU lets the ring run on for the post-trigger
//samples and HISTORY_STOP_MARGIN more, counted from when the interrupt runs; the samples written between
//the trigger and the interrupt (its latency, a microsecond or two) come on top. The ring keeps
//HISTORY_RESERVE samples beyond pre + post for both, so that the pre-trigger samples are not overwritten
#define HISTORY_STOP_MARGIN 1024
#define HISTORY_RESERVE 4096
//The CPU waits for the post-trigger samples in the interrupt, so their time is bounded
#define HISTORY_MAX_POST_US 5000
//While a history capture runs, the watchdog restarts the board if the main loop stops looking after it
//(CaptureKeepAlive) for this long: a hang in the new capture type must not need the board unplugged
#define HISTORY_WATCHDOG_MS 1000
//How far before the trigger input's first set sample the trigger's own edge or pattern is looked for
#define HISTORY_REFINE_WINDOW 32

static void history_capture_completed();

//Edge trigger for a history capture, in RAM: the polarity of its two WAITs is set per capture. Its in
//base is the trigger channel's pin, its set pin the trigger output (GPIO0)
uint16_t HISTORY_EDGE_TRIGGER_program_instructions[] = {
    0xe000, //  0: set    pins, 0             trigger output low
    0x2020, //  1: wait   0 pin, 0            the line inactive first, so one already active does not trigger (I2)
    0x20a0, //  2: wait   1 pin, 0            then the edge
    0xe001, //  3: set    pins, 1             trigger output high
    0x0004, //  4: jmp    4                   and held
};

struct pio_program HISTORY_EDGE_TRIGGER_program = {
    .instructions = HISTORY_EDGE_TRIGGER_program_instructions,
    .length = 5,
    .origin = -1,
};

//Capture program for a history capture, in RAM: one IN from the pins, shifting right into 32-bit autopushes.
//Its bit count is set per capture to the mode's width, so that 8- and 16-channel samples are packed 4 or 2 to
//a push, in memory in the order taken, and the ring's DMA moves a word every 4 or 2 samples instead of every
//one (I17)
uint16_t HISTORY_CAPTURE_program_instructions[] = {
    0x4000, //  0: in     pins, 32            (the bit count, 0 for 32, set per capture)
};

struct pio_program HISTORY_CAPTURE_program = {
    .instructions = HISTORY_CAPTURE_program_instructions,
    .length = 1,
    .origin = -1,
};

static uint8_t lastHistoryTriggerPinCount;          //The history capture's trigger's channel count (1 for an edge)
static const pio_program_t* historyTriggerProgram;  //The trigger program loaded, so that the cleanup removes that one
static uint32_t historyValidPre;                    //Pre-trigger samples really captured, found by GetBuffer
static uint32_t historySamplesPerWord;              //Samples in each word the ring's DMA moves: 4, 2 or 1 (I17)
static bool historyExternal;                        //Triggered by the trigger input itself, with no trigger program (I20)

#endif

//A history capture's samples from its trigger sample to the first with the trigger input set, found by GetBuffer;
//-1 for other captures (I20, the status block's triggerInputOffset)
static int32_t historyInputOffset = -1;

//-----------------------------------------------------------------------------
//--------------Complex trigger PIO program------------------------------------
//-----------------------------------------------------------------------------
#ifdef SUPPORTS_COMPLEX_TRIGGER

#define COMPLEX_TRIGGER_wrap_target 0
#define COMPLEX_TRIGGER_wrap 8

uint16_t COMPLEX_TRIGGER_program_instructions[] = {
            //     .wrap_target
    0x80a0, //  0: pull   block                      
    0x6020, //  1: out    x, 32                      
    0xe000, //  2: set    pins, 0                    
    0xc007, //  3: irq    nowait 7                   
    0xa0e0, //  4: mov    osr, pins                  
    0x6044, //  5: out    y, 4                       
    0x00a4, //  6: jmp    x != y, 4                  
    0xe001, //  7: set    pins, 1                    
    0x0008, //  8: jmp    8                          
            //     .wrap
};

struct pio_program COMPLEX_TRIGGER_program = {
    .instructions = COMPLEX_TRIGGER_program_instructions,
    .length = 9,
    .origin = -1,
};

static inline pio_sm_config COMPLEX_TRIGGER_program_get_default_config(uint offset) {
    pio_sm_config c = pio_get_default_sm_config();
    sm_config_set_wrap(&c, offset + COMPLEX_TRIGGER_wrap_target, offset + COMPLEX_TRIGGER_wrap);
    return c;
}
#endif
//-----------------------------------------------------------------------------
//--------------Complex trigger PIO program END--------------------------------
//-----------------------------------------------------------------------------

//-----------------------------------------------------------------------------
//--------------Fast trigger PIO program---------------------------------------
//-----------------------------------------------------------------------------
#ifdef SUPPORTS_COMPLEX_TRIGGER

#define FAST_TRIGGER_wrap_target 0
#define FAST_TRIGGER_wrap 31

uint16_t FAST_TRIGGER_program_instructions[32];

struct pio_program FAST_TRIGGER_program = {
    .instructions = FAST_TRIGGER_program_instructions,
    .length = 32,
    .origin = 0,
};

static inline pio_sm_config FAST_TRIGGER_program_get_default_config(uint offset) {
    pio_sm_config c = pio_get_default_sm_config();
    sm_config_set_wrap(&c, offset + FAST_TRIGGER_wrap_target, offset + FAST_TRIGGER_wrap);
    sm_config_set_sideset(&c, 1, false, false);
    return c;
}

//Creates the fast trigger PIO program
uint8_t create_fast_trigger_program(uint8_t pattern, uint8_t length)
{
    //This creates a 32 instruction jump table. Each instruction is a MOV PC, PINS except for the addresses that
    //match the specified pattern.

    uint8_t i;
    uint8_t mask = (1 << length) - 1; //Mask for testing address vs pattern
    uint8_t first = 255;

    for(i = 0; i < 32; i++)
    {
        if((i & mask) == pattern)
            FAST_TRIGGER_program_instructions[i] = 0x1000 | i; //JMP i SIDE 1
        else
        {
            FAST_TRIGGER_program_instructions[i] = 0xA0A0;     //MOV PC, PINS SIDE 0
            first = i;
        }
    }

    return first;
}
#endif
//-----------------------------------------------------------------------------
//--------------Fast trigger PIO program END-----------------------------------
//-----------------------------------------------------------------------------

//Find the last captured sample index
uint32_t find_capture_tail()
{
    int transferCount;

    switch(lastCaptureMode)
    {
        case MODE_8_CHANNEL:
            transferCount = CAPTURE_BUFFER_SIZE;
            break;
        case MODE_16_CHANNEL:
            transferCount = CAPTURE_BUFFER_SIZE / 2;
            break;
        case MODE_24_CHANNEL:
            transferCount = CAPTURE_BUFFER_SIZE / 4;
            break;
    }

    //A history capture's DMA moves 32-bit words in every mode, each holding historySamplesPerWord samples (I17)
    #ifdef SUPPORTS_COMPLEX_TRIGGER
    if(lastCaptureType == CAPTURE_TYPE_HISTORY)
        transferCount = CAPTURE_BUFFER_SIZE / 4;
    #endif

    //The last samples may still be on their way: wait until the DMA has taken them from the FIFO, then for its last write, and
    //for the hand-over if that was the buffer's last. Both take well under a microsecond. A cancelled capture's DMA is
    //stopped (StopCapture), so its FIFO may never empty, hence the limit. This was a wait of 5 ms, which every capture
    //paid, and a cancelled one with interrupts off
    uint32_t began = time_us_32();

    while(!pio_sm_is_rx_fifo_empty(capturePIO, sm_Capture) && time_us_32() - began < 100)
        tight_loop_contents();

    busy_wait_us_32(2);

    //Which DMA channel is busy (in the middle of a transfer), and how far it has got; CAPTURE_TAIL_UNKNOWN if
    //neither is, which GetBuffer then refuses (F2)
    bool busy0 = dma_channel_is_busy(dmaPingPong0);
    bool busy1 = dma_channel_is_busy(dmaPingPong1);

    uint32_t tail = captureTailFromDMA(transferCount, busy0, dma_channel_hw_addr(dmaPingPong0)->transfer_count,
                                       busy1, dma_channel_hw_addr(dmaPingPong1)->transfer_count);

    //A history capture's tail is then a word: its last sample is the word's last (I17)
    #ifdef SUPPORTS_COMPLEX_TRIGGER
    if(lastCaptureType == CAPTURE_TYPE_HISTORY && tail != CAPTURE_TAIL_UNKNOWN)
        tail = tail * historySamplesPerWord + historySamplesPerWord - 1;
    #endif

    return tail;
}

//Disable the trigger GPIOs to avoid triggering again a chained device
void disable_gpios()
{
    #ifdef SUPPORTS_COMPLEX_TRIGGER
    gpio_deinit(COMPLEX_TRIGGER_OUT_PIN);
    gpio_deinit(COMPLEX_TRIGGER_IN_PIN); 
    #endif

    for(uint8_t i = 0; i < lastCapturePinCount; i++)
        gpio_deinit(lastCapturePins[i]);


    gpio_set_inover(lastTriggerPin, 0);
}

//The capture state machine's clock divider for a sample rate, for a program that takes cyclesPerSample
//cycles per sample. The caller checks freq against MAX_FREQ or MAX_BLAST_FREQ first, so the product cannot wrap
static float captureClockDivider(uint32_t freq, uint32_t cyclesPerSample)
{
    return (float)clock_get_hz(clk_sys) / (float)(freq * cyclesPerSample);
}

//Can the PIO make this divider? sm_config_set_clkdiv keeps its integer part in 16 bits and checks the range
//only when parameter assertions are on, which they are not in our builds: a divider of 65536 or more would
//wrap, and the PIO would sample faster than asked, without error (F13)
static bool clockDividerFits(float clockDiv)
{
    return clockDiv >= 1.0f && clockDiv < 65536.0f;
}

//The capture state machine's clock divider as the PIO holds it, in 256ths
static uint32_t captureClkDiv256()
{
    uint32_t clkdiv = capturePIO->sm[sm_Capture].clkdiv;

    return ((clkdiv & PIO_SM0_CLKDIV_INT_BITS) >> PIO_SM0_CLKDIV_INT_LSB) * 256 +
           ((clkdiv & PIO_SM0_CLKDIV_FRAC_BITS) >> PIO_SM0_CLKDIV_FRAC_LSB);
}

//Record whether the capture state machine has stalled on a full RX FIFO since pio_sm_init cleared the
//flag (I3, F18). With autopush the IN instruction then waits, so the samples due while it waited were
//never taken and every later one is late.
//A finished ring-mode program has stopped sampling (it waits in LOCK), so the flag covers exactly the
//capture. Blast's program samples until it is stopped, which is done before this is called; until
//then the drain channel empties its FIFO, which it can be too slow to do near one sample per clock
//(see BLAST_OVERRUN_KNOWN_MIN_CLKDIV_256). A cancel stops the DMA first, so it can set the flag itself;
//a cancelled capture's data is not sent.
//Also records, for the status block (I10), when the capture ended and the state machine's divider,
//which the PIO keeps to 1/256 of a cycle however the requested rate was rounded.
static void recordCaptureEnd()
{
    lastEndMicros = time_us_32();
    lastClkDiv256 = captureClkDiv256();

    if(lastCaptureType == CAPTURE_TYPE_BLAST && lastClkDiv256 < BLAST_OVERRUN_KNOWN_MIN_CLKDIV_256)
        lastCaptureOverrun = OVERRUN_UNKNOWN;
    else
        lastCaptureOverrun = (capturePIO->fdebug & (1u << (PIO_FDEBUG_RXSTALL_LSB + sm_Capture))) ? OVERRUN_DETECTED : OVERRUN_NONE;
}

//DMA channel handler, not in memory to speed it up
void __not_in_flash_func(dma_handler)()
{
    //Each channel writes the whole buffer, so either one finishing means it has wrapped (I10)
    ringWrapped = true;

    //Did channel0 triggered the irq?
    if(dma_channel_get_irq0_status(dmaPingPong0))
    {
        //Clear the irq
        dma_channel_acknowledge_irq0(dmaPingPong0);
        //Rewrite the write address without triggering the channel
        dma_channel_set_write_addr(dmaPingPong0, captureBuffer, false);
    }
    else
    {
        //Clear the irq
        dma_channel_acknowledge_irq0(dmaPingPong1);
        //Rewrite the write address without triggering the channel
        dma_channel_set_write_addr(dmaPingPong1, captureBuffer, false);
    }

}

void abort_DMAs()
{
    hw_clear_bits(&dma_hw->ch[dmaPingPong0].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
    hw_clear_bits(&dma_hw->ch[dmaPingPong1].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);

    //Abort any pending transfer
    dma_channel_abort(dmaPingPong0);
    dma_channel_abort(dmaPingPong1);

    //Disable IRQ0
    dma_channel_set_irq0_enabled(dmaPingPong0, false);
    dma_channel_set_irq0_enabled(dmaPingPong1, false);
    irq_set_enabled(DMA_IRQ_0, false);

    //Clear both channels' completion flags: one that completed while interrupts were off (StopCapture)
    //keeps its flag, and the next capture to claim the channel would take its handler at once when it
    //enables the interrupt
    dma_hw->intr = (1u << dmaPingPong0) | (1u << dmaPingPong1);

    irq_remove_handler (DMA_IRQ_0, dma_handler);

    //Unclaim the channels
    dma_channel_unclaim(dmaPingPong0);
    dma_channel_unclaim(dmaPingPong1);

    //Restore DMA priority to normal (configureCaptureDMAs raised it)
    bus_ctrl_hw->priority = 0;
}

#ifdef SUPPORTS_COMPLEX_TRIGGER

//Triggered when a fast capture ends
void fast_capture_completed()
{
    recordCaptureEnd();

    //Disable the GPIO's
    disable_gpios();

    lastTail = find_capture_tail();

    //Abort DMA channels
    abort_DMAs();

    //Clear PIO interrupt 0 (a fast capture has no handler: its end is polled, see check_fast_interrupt)
    pio_interrupt_clear(capturePIO, 0);

    //Stop PIO capture program and clear
    pio_sm_set_enabled(capturePIO, sm_Capture, false);
    pio_sm_unclaim(capturePIO, sm_Capture);

    pio_remove_program(capturePIO, &FAST_CAPTURE_program, captureOffset);

    //Stop PIO trigger program and clear
    pio_sm_set_enabled(triggerPIO, sm_Trigger, false);
    pio_sm_set_pins(triggerPIO, sm_Trigger, 0);
    pio_sm_unclaim(triggerPIO, sm_Trigger);
    
    pio_remove_program(triggerPIO, &FAST_TRIGGER_program, triggerOffset);

    //Mark the capture as finished
    captureFinished = true;
}

//Check if the capture has finished, this is done because the W messes the PIO interrupts
void check_fast_interrupt()
{
    if(lastCaptureType == CAPTURE_TYPE_FAST && capturePIO->irq & 1)
        fast_capture_completed();
}

//Triggered when a complex capture ends
void complex_capture_completed()
{
    recordCaptureEnd();

    //Disable the GPIO's
    disable_gpios();

    lastTail = find_capture_tail();

    //Abort DMA channels
    abort_DMAs();

    //Clear PIO interrupt 0 and unhook handler
    pio_interrupt_clear(capturePIO, 0);
    irq_set_enabled(PIO0_IRQ_0, false);
    irq_remove_handler(PIO0_IRQ_0, complex_capture_completed);

    //Stop PIO capture program and clear
    pio_sm_set_enabled(capturePIO, sm_Capture, false);
    pio_sm_unclaim(capturePIO, sm_Capture);
    
    pio_remove_program(capturePIO, &COMPLEX_CAPTURE_program, captureOffset);

    //Stop PIO trigger program and clear
    pio_sm_set_enabled(capturePIO, sm_Trigger, false);
    pio_sm_set_pins(capturePIO, sm_Trigger, 0);
    pio_sm_unclaim(capturePIO, sm_Trigger);
    
    pio_remove_program(capturePIO, &COMPLEX_TRIGGER_program, triggerOffset);
    
    //Mark the capture as finished
    captureFinished = true;
}

#endif


//Triggered when a blast capture ends
void blast_capture_completed()
{
    //Stop sampling before anything else: the program samples for as long as it runs, and only the
    //drain channel, aborted below, keeps its FIFO from filling. Then the overrun flag covers exactly
    //the capture (I3)
    pio_sm_set_enabled(capturePIO, sm_Capture, false);
    recordCaptureEnd();

    //Clear the irq
    dma_channel_acknowledge_irq0(dmaPingPong0);

    //Clear both enables before the aborts: the RP2350 needs the enable bits of a channel and of the
    //channels chained to it cleared before an abort, or they can be re-triggered (erratum E5, per the
    //SDK's dma_channel_abort)
    hw_clear_bits(&dma_hw->ch[dmaPingPong0].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
    hw_clear_bits(&dma_hw->ch[dmaPingPong1].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);

    //Abort any pending transfer: a cancelled blast leaves the channel paused mid-transfer, and the
    //next capture to claim it would resume the stale count (F1). The drain channel runs until aborted
    dma_channel_abort(dmaPingPong0);
    dma_channel_abort(dmaPingPong1);

    //Disable IRQ0
    dma_channel_set_irq0_enabled(dmaPingPong0, false);
    irq_set_enabled(DMA_IRQ_0, false);

    //Clear both channels' completion flags, as abort_DMAs does: the next capture to claim a channel
    //would otherwise take its handler at once when it enables the interrupt
    dma_hw->intr = (1u << dmaPingPong0) | (1u << dmaPingPong1);

    irq_remove_handler (DMA_IRQ_0, blast_capture_completed);

    //Unclaim the channels
    dma_channel_unclaim(dmaPingPong0);
    dma_channel_unclaim(dmaPingPong1);

    //Restore DMA priority to normal
    bus_ctrl_hw->priority = 0;

    //The DMA wrote the samples from index 0, so the last is at lastPostSize - 1. lastPostSize itself dropped the
    //first sample, the trigger's, and sent one never written (F8)
    lastTail = lastPostSize - 1;

    //Release the PIO program (stopped above) and clear
    pio_sm_unclaim(capturePIO, sm_Capture);
    
    pio_remove_program(capturePIO, &BLAST_CAPTURE_program, captureOffset);

    //Mark the capture as finished
    captureFinished = true;
}


//Triggered when a simple capture ends
void simple_capture_completed()
{
    recordCaptureEnd();

    //Disable the GPIO's
    disable_gpios();

    lastTail = find_capture_tail();

    //Abort DMA channels
    abort_DMAs();

    //Clear PIO interrupt 0 and unhook handler
    pio_interrupt_clear(capturePIO, 0);
    irq_set_enabled(PIO0_IRQ_0, false);
    irq_remove_handler(PIO0_IRQ_0, simple_capture_completed);

    //Clear PIO interrupt 1, disable NMI and reset systick
    pio_interrupt_clear (capturePIO, 1);
    pio_set_irq1_source_enabled(capturePIO, pis_interrupt1, false);

    //Unhook the burst timestamp handlers if they were hooked. Tested by flag, not by timestampIndex,
    //which is 0 before the first stamp and could wrap (F5)
    if(burstsMeasured)
    {
#if defined(BUILD_PICO_2)
        EPPB->NMI_MASK0 = 0;
#else
        syscfg_hw->proc0_nmi_mask = 0;
#endif
        exception_restore_handler(NMI_EXCEPTION, oldNMIHandler);
        systick_hw->csr = 0;

        //StopCapture calls this with interrupts off. A SysTick wrap meanwhile (there is one every 42 ms at 400 MHz) leaves
        //its interrupt pending, and stopping the counter does not clear that. Once interrupts were on again it ran the
        //handler restored below, the SDK's default, whose breakpoint locked up the board until it was unplugged. So clear it
#if defined(BUILD_PICO_2)
        scb_hw->icsr = M33_ICSR_PENDSTCLR_BITS;
#else
        scb_hw->icsr = M0PLUS_ICSR_PENDSTCLR_BITS;
#endif
        exception_restore_handler(SYSTICK_EXCEPTION, oldSysTickHandler);
        burstsMeasured = false;
    }

    //Stop PIO program and clear
    pio_sm_set_enabled(capturePIO, sm_Capture, false);
    pio_sm_unclaim(capturePIO, sm_Capture);

    pio_remove_program(capturePIO, simpleCaptureProgram, captureOffset);

    //Mark the capture as finished
    captureFinished = true;

}

//TODO: HERE
void configureBlastDMA(CHANNEL_MODE channelMode, uint32_t length)
{
    enum dma_channel_transfer_size transferSize;
    dma_channel_config dmaConfig;

    switch(channelMode)
    {
        case MODE_8_CHANNEL:
            transferSize = DMA_SIZE_8;
            break;
        case MODE_16_CHANNEL:
            transferSize = DMA_SIZE_16;
            break;
        case MODE_24_CHANNEL:
            transferSize = DMA_SIZE_32;
            break;
    }

    dmaPingPong0 = dma_claim_unused_channel(true);
    dmaPingPong1 = dma_claim_unused_channel(true);

    //Configure first capture DMA
    dmaConfig = dma_channel_get_default_config(dmaPingPong0);
    channel_config_set_read_increment(&dmaConfig, false); //Do not increment read address
    channel_config_set_write_increment(&dmaConfig, true); //Increment write address
    channel_config_set_transfer_data_size(&dmaConfig, transferSize); //Transfer size is based on capture mode
    channel_config_set_dreq(&dmaConfig, pio_get_dreq(capturePIO, sm_Capture, false)); //Set DREQ as RX FIFO
    channel_config_set_enable(&dmaConfig, true); //Enable the channel

    //Hand over to the drain channel after the last sample, but only where the overrun flag can be
    //trusted (I3, I10). With the drain, a 400 MS/s blast's completion handler finished 0.67 s late,
    //which is the drain's whole count, while one at 200 MS/s did not; without it, both are on time
    //(measured on board 1). Most likely the drain, reading the PIO's FIFO on every cycle with the DMA's
    //bus priority, keeps the CPU from the PIO's registers, which the handler touches first. Without the
    //drain the program stalls after the last sample, which only sets the flag that is reported as
    //unknown at those rates anyway.
    if(captureClkDiv256() >= BLAST_OVERRUN_KNOWN_MIN_CLKDIV_256)
        channel_config_set_chain_to(&dmaConfig, dmaPingPong1);

    dma_channel_set_irq0_enabled(dmaPingPong0, true); //Enable IRQ 0

    //Configure the drain channel (I3). The blast program samples until it is stopped, so without this
    //its FIFO would fill as soon as the capture channel finished, and the stall would set the overrun
    //flag on every capture. This keeps emptying the FIFO into blastDrainSink until the completion
    //handler has stopped the program; its count, about 0.67 s at 400 MS/s, only has to outlast the
    //handler's latency. It also makes the overrun flag cover the hand-over between two channels at the
    //blast rate.
    dma_channel_config drainConfig = dma_channel_get_default_config(dmaPingPong1);
    channel_config_set_read_increment(&drainConfig, false);
    channel_config_set_write_increment(&drainConfig, false);
    channel_config_set_transfer_data_size(&drainConfig, DMA_SIZE_32);
    channel_config_set_dreq(&drainConfig, pio_get_dreq(capturePIO, sm_Capture, false));
    channel_config_set_enable(&drainConfig, true);

    //Set interrupt handler and enable it
    irq_set_exclusive_handler(DMA_IRQ_0, blast_capture_completed);
    irq_set_enabled(DMA_IRQ_0, true);
    irq_set_priority(DMA_IRQ_0, 0);

    //Full priority to the DMA
    bus_ctrl_hw->priority = BUSCTRL_BUS_PRIORITY_DMA_W_BITS | BUSCTRL_BUS_PRIORITY_DMA_R_BITS;

    dma_channel_configure(dmaPingPong1, &drainConfig, &blastDrainSink, &capturePIO->rxf[sm_Capture], 0x0FFFFFFF, false); //Configure the drain channel but don't trigger it
    dma_channel_configure(dmaPingPong0, &dmaConfig, captureBuffer, &capturePIO->rxf[sm_Capture], length, true); //Configure the channel and trigger it

}

//Configure the two DMA channels of the ring, each writing the whole buffer in count transfers of transferSize
static void configureRingDMAs(enum dma_channel_transfer_size transferSize, uint32_t count)
{
    dma_channel_config dmaPingPong0Config;
    dma_channel_config dmaPingPong1Config;

    transferCount = count;

    dmaPingPong0 = dma_claim_unused_channel(true);
    dmaPingPong1 = dma_claim_unused_channel(true);

    //Nothing written yet (I10)
    ringWrapped = false;

    //Configure first capture DMA
    dmaPingPong0Config = dma_channel_get_default_config(dmaPingPong0);
    channel_config_set_read_increment(&dmaPingPong0Config, false); //Do not increment read address
    channel_config_set_write_increment(&dmaPingPong0Config, true); //Increment write address
    channel_config_set_transfer_data_size(&dmaPingPong0Config, transferSize); //Transfer size is based on capture mode
    channel_config_set_chain_to(&dmaPingPong0Config, dmaPingPong1); //Chain to the second dma channel
    channel_config_set_dreq(&dmaPingPong0Config, pio_get_dreq(capturePIO, sm_Capture, false)); //Set DREQ as RX FIFO
    channel_config_set_enable(&dmaPingPong0Config, true); //Enable the channel

    dma_channel_set_irq0_enabled(dmaPingPong0, true); //Enable IRQ 0

    //Configure second capture DMA
    dmaPingPong1Config = dma_channel_get_default_config(dmaPingPong1);
    channel_config_set_read_increment(&dmaPingPong1Config, false); //Do not increment read address
    channel_config_set_write_increment(&dmaPingPong1Config, true); //Increment write address
    channel_config_set_transfer_data_size(&dmaPingPong1Config, transferSize); //Transfer size is based on capture mode
    channel_config_set_chain_to(&dmaPingPong1Config, dmaPingPong0); //Chain to the first dma channel
    channel_config_set_dreq(&dmaPingPong1Config, pio_get_dreq(capturePIO, sm_Capture, false)); //Set DREQ as RX FIFO
    channel_config_set_enable(&dmaPingPong1Config, true); //Enable the channel

    dma_channel_set_irq0_enabled(dmaPingPong1, true); //Enable IRQ 0

    //Set interrupt handler and enable it
    irq_set_exclusive_handler(DMA_IRQ_0, dma_handler);
    irq_set_enabled(DMA_IRQ_0, true);
    irq_set_priority(DMA_IRQ_0, 0);

    //Full priority to the DMA, as for blast: a stall longer than the FIFO's depth loses samples (I3).
    //abort_DMAs restores it
    bus_ctrl_hw->priority = BUSCTRL_BUS_PRIORITY_DMA_W_BITS | BUSCTRL_BUS_PRIORITY_DMA_R_BITS;

    dma_channel_configure(dmaPingPong1, &dmaPingPong1Config, captureBuffer, &capturePIO->rxf[sm_Capture], transferCount, false); //Configure the channel but don't trigger it
    dma_channel_configure(dmaPingPong0, &dmaPingPong0Config, captureBuffer, &capturePIO->rxf[sm_Capture], transferCount, true); //Configure the and trigger it

}

//Configure the two DMA channels, one transfer per sample of the mode's width
void configureCaptureDMAs(CHANNEL_MODE channelMode)
{
    switch(channelMode)
    {
        case MODE_8_CHANNEL:
            configureRingDMAs(DMA_SIZE_8, CAPTURE_BUFFER_SIZE);
            break;
        case MODE_16_CHANNEL:
            configureRingDMAs(DMA_SIZE_16, CAPTURE_BUFFER_SIZE / 2);
            break;
        case MODE_24_CHANNEL:
            configureRingDMAs(DMA_SIZE_32, CAPTURE_BUFFER_SIZE / 4);
            break;
    }
}

//Stops the capture if it is still running. Returns true if it was, false if it had already finished,
//so that its data can still be sent (the capture timeout, I12, needs to tell the two apart)
bool StopCapture()
{
    bool stopped = false;

    //Interrupts off before captureFinished is tested, so that a completion interrupt cannot run the
    //teardown between the test and the teardown below, which would then run it twice (F16)
    uint32_t int_status = save_and_disable_interrupts();

    #ifdef SUPPORTS_COMPLEX_TRIGGER

    //A Fast capture's end raises no interrupt and is polled (check_fast_interrupt): one that has
    //ended but not yet been polled has finished, not been stopped
    if(!captureFinished && lastCaptureType == CAPTURE_TYPE_FAST && (capturePIO->irq & 1))
        fast_capture_completed();

    #endif

    if(!captureFinished)
    {
        stopped = true;

        //Ensure the DMA channels are stopped, else they will overrun the buffer when the interrupts are disabled.
        //Every capture type claims both channels (a blast's second is its drain channel, I3), so neither
        //can be a channel someone else owns (F14)
        hw_clear_bits(&dma_hw->ch[dmaPingPong0].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);
        hw_clear_bits(&dma_hw->ch[dmaPingPong1].al1_ctrl, DMA_CH0_CTRL_TRIG_EN_BITS);

        #ifdef SUPPORTS_COMPLEX_TRIGGER

        if(lastCaptureType == CAPTURE_TYPE_SIMPLE)
            simple_capture_completed();
        else if(lastCaptureType == CAPTURE_TYPE_COMPLEX)
            complex_capture_completed();
        else if(lastCaptureType == CAPTURE_TYPE_FAST)
            fast_capture_completed();
        else if(lastCaptureType == CAPTURE_TYPE_BLAST)
            blast_capture_completed();
        else if(lastCaptureType == CAPTURE_TYPE_HISTORY)
            history_capture_completed();

        #else

        if(lastCaptureType == CAPTURE_TYPE_SIMPLE)
            simple_capture_completed();
        else if(lastCaptureType == CAPTURE_TYPE_BLAST)
            blast_capture_completed();

        #endif
    }

    restore_interrupts(int_status);

    return stopped;
}

/// @brief Checks the parts of a capture request that every capture type shares (I5): the channel
/// mode and the capture channels.
/// @param captureMode Channel mode requested
/// @param capturePins Capture channels requested
/// @param capturePinCount Number of capture channels
/// @return The number of samples the buffer holds in this channel mode, or 0 if the request is invalid
static uint32_t validateCaptureRequest(CHANNEL_MODE captureMode, const uint8_t* capturePins, uint8_t capturePinCount)
{
    uint32_t maxSamples;
    uint8_t modeChannels;

    switch(captureMode)
    {
        case MODE_8_CHANNEL:
            maxSamples = CAPTURE_BUFFER_SIZE;
            modeChannels = 8;
            break;
        case MODE_16_CHANNEL:
            maxSamples = CAPTURE_BUFFER_SIZE / 2;
            modeChannels = 16;
            break;
        case MODE_24_CHANNEL:
            maxSamples = CAPTURE_BUFFER_SIZE / 4;
            modeChannels = 24;
            break;
        default:
            return 0; //Unknown channel mode (F22)
    }

    //GetBuffer packs each channel's bit at its position in the list, so the mode must have a bit
    //for every channel (F69), and lastCapturePins holds MAX_CHANNELS of them
    if(capturePinCount < 1 || capturePinCount > modeChannels || capturePinCount > MAX_CHANNELS)
        return 0;

    //Capture channels index pinMap, whose entry MAX_CHANNELS is the trigger input, not a channel (F3)
    for(uint8_t i = 0; i < capturePinCount; i++)
        if(capturePins[i] >= MAX_CHANNELS)
            return 0;

    return maxSamples;
}

#ifdef SUPPORTS_COMPLEX_TRIGGER

//The Complex and Fast capture programs read 29 pins from INPUT_PIN_BASE ("in pins 29"), and push every 29 bits.
//That reaches the last channel when INPUT_PIN_BASE is 2 (GPIO28), but on the RP2040-Zero, whose INPUT_PIN_BASE is
//0, channel 20 is GPIO29 and was never read (F10). There the programs are loaded with those reads widened to 30
//bits, and the autopush threshold with them.
#if INPUT_PIN_BASE == 0
    #define TRIGGERED_CAPTURE_IN_BITS 30
#else
    #define TRIGGERED_CAPTURE_IN_BITS 29
#endif

//Loads a Complex or Fast capture program into capturePIO, with its "in pins 29" reads set to
//TRIGGERED_CAPTURE_IN_BITS
static uint addTriggeredCaptureProgram(const pio_program_t* program)
{
    uint16_t instructions[32];
    pio_program_t widened = *program;

    for(uint i = 0; i < program->length; i++)
    {
        uint16_t instruction = program->instructions[i];

        if(instruction == pio_encode_in(pio_pins, 29))
            instruction = pio_encode_in(pio_pins, TRIGGERED_CAPTURE_IN_BITS);

        instructions[i] = instruction;
    }

    //pio_add_program copies the instructions into the PIO's memory, so the local array may go
    widened.instructions = instructions;
    return pio_add_program(capturePIO, &widened);
}

bool StartCaptureFast(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode)
{
    
    //ABOUT THE FAST TRIGGER
    //
    //The fast trigger is an evolution of the complex trigger.
    //Like the complex trigger this is a sepparate program that checks for a pattern to trigger the capture program second stage.
    //
    //The main difference is the maximum length of the pattern to match and the sampling speed. This fast trigger
    //can only use a pattern up to 5 bits, but it captures at maximum speed of 100Msps (it could even sample up to 200Mhz but to match the
    //maximum speed of the sampling it is limited to 100Msps).
    //To achieve this the program occupies all 32 instructions of a PIO module, this is basically a jump table, each
    //instruction moves the pin values to the program counter except for the ones that match the pattern, which activate the
    //trigger pin using the side pins and create an infinite loop jumping to itself (basically a JMP currentpc SIDE 1).
    //
    //This solves the speed and latency problem, the speed reaches 100Msps and the latency is reduced to a maximum of 2 cycles, but
    //still can glitch on low speeds and also occupies a complete PIO module (but we have one unused, so its not a problem)


    //Bad channel mode or channels?
    uint32_t maxSamples = validateCaptureRequest(captureMode, capturePins, capturePinCount);

    if(maxSamples == 0)
        return false;

    //Too many or too few samples requested? Each length is checked on its own, so that a huge one
    //cannot wrap the sum (F39); the program counts postLength - 1, so it must be at least 1
    if(postLength < 1 || preLength > maxSamples || postLength > maxSamples || preLength + postLength > maxSamples)
        return false;

    //Frequency too high, or one the divider cannot make (F13)?
    if(freq == 0 || freq > MAX_FREQ || !clockDividerFits(captureClockDivider(freq, 2)))
        return false;

    //Bad trigger? The value must fit in the trigger's channels, or it can never match (F3)
    if(triggerPinBase > 15 || triggerPinCount > 5 || triggerPinCount < 1 || triggerPinCount + triggerPinBase > 16 ||
       triggerValue >= (1u << triggerPinCount))
        return false;

    //Clear capture buffer (to avoid sending bad data if the trigger happens before the presamples are filled)
    memset(captureBuffer, 0, sizeof(captureBuffer));

    //Store info about the capture
    lastPreSize = preLength;
    lastPostSize = postLength;
    lastLoopCount = 0;
    lastCapturePinCount = capturePinCount;
    lastCaptureComplexFast = true;
    lastTriggerPinInverted = false;
    lastCaptureMode = captureMode;

    //Clear capture status and process flags, and set the capture type, before the hardware starts: a
    //capture that completes within a few cycles would otherwise have its completion overwritten (F15)
    captureFinished = false;
    captureProcessed = false;
    lastStartMicros = time_us_32();
    lastCaptureType = CAPTURE_TYPE_FAST;

    //Map channels to pins
    for(uint8_t i = 0; i < capturePinCount; i++)
        lastCapturePins[i] = pinMap[capturePins[i]];

    //Store trigger info, and its pattern as the samples show it (I21)
    triggerPinBase = pinMap[triggerPinBase];
    lastTriggerPinBase = triggerPinBase;
    setTriggerCondition(INPUT_PIN_BASE, rawSampleBits(captureMode), triggerPinBase, triggerPinCount, triggerValue);

    //Calculate clock divider based on frequency, it generates a clock 2x faster than the capture freequency
    float clockDiv = captureClockDivider(freq, 2);

    //Store the PIO units and clear program memory
    capturePIO = pio1; //Cannot clear it in PIO1 because the W uses PIO1 to transfer data
    triggerPIO = pio0;

    pio_clear_instruction_memory(triggerPIO);

    //Configure 24 + 2 IO's to be used by the PIO (24 channels + 2 trigger pins)
    pio_gpio_init(triggerPIO, COMPLEX_TRIGGER_OUT_PIN);
    pio_gpio_init(capturePIO, COMPLEX_TRIGGER_IN_PIN);

    for(uint8_t i = 0; i < 24; i++)
        pio_gpio_init(capturePIO, pinMap[i]);

    //Configure capture SM
    sm_Capture = pio_claim_unused_sm(capturePIO, true); 
    pio_sm_clear_fifos(capturePIO, sm_Capture);
    pio_sm_restart(capturePIO, sm_Capture);
    captureOffset = addTriggeredCaptureProgram(&FAST_CAPTURE_program);

    //Modified for the W
    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    //Configure state machines
    pio_sm_config smConfig = FAST_CAPTURE_program_get_default_config(captureOffset);

    //Inputs start at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to 2x required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per TRIGGERED_CAPTURE_IN_BITS bits (29, or 30 on the Zero)
    sm_config_set_in_shift(&smConfig, false, true, TRIGGERED_CAPTURE_IN_BITS);

    //Configure fast trigger pin (COMPLEX_TRIGGER_IN_PIN) as JMP pin.
    sm_config_set_jmp_pin(&smConfig, COMPLEX_TRIGGER_IN_PIN);

    //Configure interrupt 0
    pio_interrupt_clear (capturePIO, 0);

    //Reset timestamp index
    timestampIndex = 0;

    //Initialize state machine
    pio_sm_init(capturePIO, sm_Capture, captureOffset, &smConfig);

    //Configure trigger SM
    sm_Trigger = pio_claim_unused_sm(triggerPIO, true);
    pio_sm_clear_fifos(triggerPIO, sm_Trigger);
    pio_sm_restart(triggerPIO, sm_Trigger);

    //Create trigger program
    uint8_t triggerFirstInstruction = create_fast_trigger_program(triggerValue, triggerPinCount);

    //Configure trigger state machine
    triggerOffset = pio_add_program(triggerPIO, &FAST_TRIGGER_program);
    pio_sm_set_consecutive_pindirs(triggerPIO, sm_Trigger, COMPLEX_TRIGGER_OUT_PIN, 1, true); //Pin COMPLEX_TRIGGER_OUT_PIN as output (connects to Pin COMPLEX_TRIGGER_IN_PIN, to trigger capture)
    pio_sm_set_consecutive_pindirs(triggerPIO, sm_Trigger, triggerPinBase, triggerPinCount, false); //Trigger pins start at triggerPinBase

    smConfig = FAST_TRIGGER_program_get_default_config(triggerOffset);

    sm_config_set_in_pins(&smConfig, triggerPinBase); //Trigger input starts at pin base
    sm_config_set_set_pins(&smConfig, COMPLEX_TRIGGER_OUT_PIN, 1); //Trigger output is a set pin
    sm_config_set_sideset_pins(&smConfig, COMPLEX_TRIGGER_OUT_PIN); //Trigger output is a side pin
    sm_config_set_clkdiv(&smConfig, 1); //Trigger always runs at max speed
    
    //Configure DMA's
    configureCaptureDMAs(captureMode);

    //Enable capture state machine
    pio_sm_set_enabled(capturePIO, sm_Capture, true);

    //Write capture length to post program
    pio_sm_put_blocking(capturePIO, sm_Capture, postLength - 1);

    //Initialize trigger state machine, starting at an instruction that does not match the pattern, which reads
    //the pins. Starting at the program's first instruction, as before, fired the trigger at once whenever the
    //pattern is 0, whatever the inputs: instruction 0 is then the match's JMP 0 SIDE 1 (F9)
    pio_sm_init(triggerPIO, sm_Trigger, triggerOffset + triggerFirstInstruction, &smConfig);
    
    //Enable trigger state machine
    pio_sm_set_enabled(triggerPIO, sm_Trigger, true);

    //We're done
    return true;
}

bool StartCaptureComplex(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode)
{
    
    //ABOUT THE COMPLEX TRIGGER
    //
    //The complex trigger is a hack to achieve the maximum speed in the capture program.
    //To get to 100Msps with a 200Mhz clock each capture must be excuted in two instructions. For this the basic
    //capture programs (the positive and negative ones) use the JMP PIN instruction, this redirects the program flow based in the
    //state of a pin, so with an IN instruction and a JMP instruction we can create a loop that captures data until the trigger pin
    //is in the correct edge and then jumps to another subroutine that captures until the post-trigger samples are met.
    //
    //Unfortunately there is no way to jump to a subroutine based in the status of more than one pin, you can jump based in the
    //comparison of the scratch registers, but this requires more than one instruction to prepare the data.
    //So, what I have implemented here is an asynchronouss trigger, a second state machine running at máximum speed checks if the trigger
    //condition is met and then notifies to the first state machine. But... there is no way to notify of something between state machines
    //except for interrupts, and interrupts blocks the code execution (you WAIT for the interrupt) so this is not viable, so we use a hack, we
    //interconnect two pins (GPIO0 and GPIO1), one is an output from the trigger state machine and the other is the JMP PIN for the capture
    //state machine. When the trigger condition is met the output pin is set to 1 so the JMP PIN pin receives this signal and we can keep
    //our capture program to use two instructions.
    //This carries some limitations, the trigger can only work up to 66Msps but the capture can go up to 100Msps as they are independent.
    //Also, as the trigger always runs at maximum speed there may happen a glitch in the trigger signal for lower capture speeds, the
    //condition may be met but for less time than a capture cycle, so the capture machine will not sample this trigger condition.
    //Finally the trigger also has some cycles of delay, 3 instructions plus 2 cycles of propagation to the ISR, so a maximum of
    //25ns of delay can happen.

    //Bad channel mode or channels?
    uint32_t maxSamples = validateCaptureRequest(captureMode, capturePins, capturePinCount);

    if(maxSamples == 0)
        return false;

    //Too many or too few samples requested? Each length is checked on its own, so that a huge one
    //cannot wrap the sum (F39); the program counts postLength - 1, so it must be at least 1
    if(postLength < 1 || preLength > maxSamples || postLength > maxSamples || preLength + postLength > maxSamples)
        return false;

    //Frequency too high, or one the divider cannot make (F13)?
    if(freq == 0 || freq > MAX_FREQ || !clockDividerFits(captureClockDivider(freq, 2)))
        return false;

    //Bad trigger? The value must fit in the trigger's channels, or it can never match (F3)
    if(triggerPinBase > 15 || triggerPinCount > 16 || triggerPinCount < 1 || triggerPinCount + triggerPinBase > 16 ||
       triggerValue >= (1u << triggerPinCount))
        return false;

    //Clear capture buffer (to avoid sending bad data if the trigger happens before the presamples are filled)
    memset(captureBuffer, 0, sizeof(captureBuffer));

    //Store info about the capture
    lastPreSize = preLength;
    lastPostSize = postLength;
    lastLoopCount = 0;
    lastCapturePinCount = capturePinCount;
    lastCaptureComplexFast = true;
    lastTriggerPinInverted = false;
    lastCaptureMode = captureMode;

    //Clear capture status and process flags, and set the capture type, before the hardware starts: a
    //capture that completes within a few cycles would otherwise have its completion overwritten (F15)
    captureFinished = false;
    captureProcessed = false;
    lastStartMicros = time_us_32();
    lastCaptureType = CAPTURE_TYPE_COMPLEX;

    //Map channels to pins
    for(uint8_t i = 0; i < capturePinCount; i++)
        lastCapturePins[i] = pinMap[capturePins[i]];

    //Store trigger info, and its pattern as the samples show it (I21)
    triggerPinBase = pinMap[triggerPinBase];
    lastTriggerPinBase = triggerPinBase;
    setTriggerCondition(INPUT_PIN_BASE, rawSampleBits(captureMode), triggerPinBase, triggerPinCount, triggerValue);

    //Calculate clock divider based on frequency, it generates a clock 2x faster than the capture freequency
    float clockDiv = captureClockDivider(freq, 2);

    //Store the PIO unit and clear program memory
    capturePIO = pio0;
    pio_clear_instruction_memory(capturePIO);

    //Configure 24 + 2 IO's to be used by the PIO (24 channels + 2 trigger pins)
    pio_gpio_init(capturePIO, COMPLEX_TRIGGER_OUT_PIN);
    pio_gpio_init(capturePIO, COMPLEX_TRIGGER_IN_PIN);

    for(uint8_t i = 0; i < 24; i++)
        pio_gpio_init(capturePIO, pinMap[i]);

    //Configure capture SM
    sm_Capture = pio_claim_unused_sm(capturePIO, true);
    pio_sm_clear_fifos(capturePIO, sm_Capture);
    pio_sm_restart(capturePIO, sm_Capture);
    captureOffset = addTriggeredCaptureProgram(&COMPLEX_CAPTURE_program);

    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    //Configure state machines
    pio_sm_config smConfig = COMPLEX_CAPTURE_program_get_default_config(captureOffset);

    //Inputs start at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to 2x required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per TRIGGERED_CAPTURE_IN_BITS bits (29, or 30 on the Zero)
    sm_config_set_in_shift(&smConfig, false, true, TRIGGERED_CAPTURE_IN_BITS);

    //Configure complex trigger pin (pin COMPLEX_TRIGGER_IN_PIN) as JMP pin.
    sm_config_set_jmp_pin(&smConfig, COMPLEX_TRIGGER_IN_PIN);

    //Configure interrupt 0
    pio_interrupt_clear (capturePIO, 0);
    pio_set_irq0_source_enabled(capturePIO, pis_interrupt0, true);
    irq_set_exclusive_handler(PIO0_IRQ_0, complex_capture_completed);
    irq_set_enabled(PIO0_IRQ_0, true);

    //Reset timestamp index
    timestampIndex = 0;

    //Initialize state machine
    pio_sm_init(capturePIO, sm_Capture, captureOffset, &smConfig);

    //Configure trigger SM
    sm_Trigger = pio_claim_unused_sm(capturePIO, true);
    pio_sm_clear_fifos(capturePIO, sm_Trigger);
    pio_sm_restart(capturePIO, sm_Trigger);

    //Modify trigger program to use the correct pins
    COMPLEX_TRIGGER_program_instructions[5] = 0x6040 | triggerPinCount;

    //Configure trigger state machine
    triggerOffset = pio_add_program(capturePIO, &COMPLEX_TRIGGER_program);
    pio_sm_set_consecutive_pindirs(capturePIO, sm_Trigger, COMPLEX_TRIGGER_OUT_PIN, 1, true); //Pin COMPLEX_TRIGGER_OUT_PIN as output (connects to Pin COMPLEX_TRIGGER_IN_PIN, to trigger capture)
    pio_sm_set_consecutive_pindirs(capturePIO, sm_Trigger, triggerPinBase, triggerPinCount, false); //Trigger pins start at triggerPinBase

    smConfig = COMPLEX_TRIGGER_program_get_default_config(triggerOffset);
    sm_config_set_in_pins(&smConfig, triggerPinBase); //Trigger input starts at pin base
    sm_config_set_set_pins(&smConfig, COMPLEX_TRIGGER_OUT_PIN, 1); //Trigger output is a set pin
    sm_config_set_clkdiv(&smConfig, 1); //Trigger always runs at max speed
    sm_config_set_in_shift(&smConfig, false, false, 0); //Trigger shifts left to right
    
    //Initialize trigger state machine
    pio_sm_init(capturePIO, sm_Trigger, triggerOffset, &smConfig); //Init trigger
    
    //Configure DMA's
    configureCaptureDMAs(captureMode);

    //Enable capture state machine
    pio_sm_set_enabled(capturePIO, sm_Capture, true);

    //Write capture length to post program
    pio_sm_put_blocking(capturePIO, sm_Capture, postLength - 1);

    //Enable trigger state machine
    pio_sm_set_enabled(capturePIO, sm_Trigger, true);

    //Write trigger value to trigger program
    pio_sm_put_blocking(capturePIO, sm_Trigger, triggerValue);

    //We're done
    return true;
}

//-----------------------------------------------------------------------------
//--------------History capture (I16)------------------------------------------
//-----------------------------------------------------------------------------

//Returned by historyWritePosition when neither ring channel is busy for longer than a hand-over takes
#define HISTORY_NO_POSITION 0xFFFFFFFFu

//The index of the next sample the ring's DMA writes. Exactly one of the ping-pong channels is busy while
//the ring runs; at a hand-over neither is for a cycle or two, so it looks again, but not for ever
static uint32_t __not_in_flash_func(historyWritePosition)(uint32_t bytesPerSample)
{
    for(int tries = 0; tries < 1000; tries++)
    {
        if(dma_channel_is_busy(dmaPingPong0))
            return (dma_hw->ch[dmaPingPong0].write_addr - (uint32_t)captureBuffer) / bytesPerSample;

        if(dma_channel_is_busy(dmaPingPong1))
            return (dma_hw->ch[dmaPingPong1].write_addr - (uint32_t)captureBuffer) / bytesPerSample;
    }

    return HISTORY_NO_POSITION;
}

//Ends a history capture: once the trigger interrupt has let the post-trigger samples in, or when
//StopCapture cancels it
static void history_capture_completed()
{
    //Stop sampling before anything else, so that the overrun flag covers exactly the capture (I3)
    pio_sm_set_enabled(capturePIO, sm_Capture, false);
    recordCaptureEnd();

    gpio_set_irq_enabled(COMPLEX_TRIGGER_IN_PIN, GPIO_IRQ_EDGE_RISE, false);
    gpio_acknowledge_irq(COMPLEX_TRIGGER_IN_PIN, GPIO_IRQ_EDGE_RISE);

    //Disable the GPIO's
    disable_gpios();

    lastTail = find_capture_tail();

    //Abort DMA channels, which also restores the bus priority
    abort_DMAs();

    //Stop the trigger program with its output low, and release both state machines and their programs. A capture
    //triggered by the trigger input itself has no trigger program (I20)
    if(!historyExternal)
    {
        pio_sm_set_enabled(triggerPIO, sm_Trigger, false);
        pio_sm_set_pins(triggerPIO, sm_Trigger, 0);
        pio_sm_unclaim(triggerPIO, sm_Trigger);
        pio_remove_program(triggerPIO, historyTriggerProgram, triggerOffset);
    }

    pio_sm_unclaim(capturePIO, sm_Capture);
    pio_remove_program(capturePIO, &HISTORY_CAPTURE_program, captureOffset);

    //The capture has ended normally: no watchdog
    watchdog_disable();

    //Mark the capture as finished
    captureFinished = true;
}

//The trigger input (GPIO1) rose: the trigger program fired. The ring runs on for the post-trigger samples
//and HISTORY_STOP_MARGIN more, then the capture ends; GetBuffer finds the trigger in the data. The wait is
//bounded: StartCaptureHistory refuses a capture whose post-trigger samples take over HISTORY_MAX_POST_US
static void __not_in_flash_func(history_trigger_callback)(uint gpio, uint32_t events)
{
    if(gpio != COMPLEX_TRIGGER_IN_PIN || lastCaptureType != CAPTURE_TYPE_HISTORY || captureFinished)
        return;

    //Only the trigger program raising its output counts: an edge on the input alone is ignored, and the
    //interrupt stays enabled. Triggered by the trigger input itself (I20), the output is the same line, which the
    //chained master raised
    if(!gpio_get(COMPLEX_TRIGGER_OUT_PIN))
        return;

    gpio_set_irq_enabled(COMPLEX_TRIGGER_IN_PIN, GPIO_IRQ_EDGE_RISE, false);

    uint32_t bytesPerSample = lastCaptureMode == MODE_8_CHANNEL ? 1 : (lastCaptureMode == MODE_16_CHANNEL ? 2 : 4);
    uint32_t ringSamples = CAPTURE_BUFFER_SIZE / bytesPerSample;
    uint32_t start = historyWritePosition(bytesPerSample);
    uint32_t needed = lastPostSize + HISTORY_STOP_MARGIN;
    uint32_t began = time_us_32();

    if(start != HISTORY_NO_POSITION)
    {
        while(true)
        {
            //Look at the DMA's registers only now and then: the DMA reads the PIO on every cycle at the blast
            //rate, on the same bus
            busy_wait_at_least_cycles(64);

            uint32_t now = historyWritePosition(bytesPerSample);

            if(now == HISTORY_NO_POSITION || (now + ringSamples - start) % ringSamples >= needed)
                break;

            //The ring has stopped, or is far slower than asked: end the capture rather than wait for ever, with
            //interrupts of this priority and lower (USB's among them) held off. GetBuffer then finds what it can
            if(time_us_32() - began > 2 * HISTORY_MAX_POST_US)
                break;
        }
    }

    history_capture_completed();
}

//Called by the main loop on every pass while a capture runs: keeps a history capture's watchdog from
//restarting the board (HISTORY_WATCHDOG_MS)
void CaptureKeepAlive()
{
    if(lastCaptureType == CAPTURE_TYPE_HISTORY && !captureFinished)
        watchdog_update();
}

bool StartCaptureHistory(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, HISTORY_TRIGGER triggerKind, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode)
{
    //ABOUT THE HISTORY CAPTURE (I16)
    //
    //Blast samples once per cycle, but only from its trigger on, and only on one channel's level. A history
    //capture samples once per state machine cycle (at most half the system clock, see below) into the ring from
    //the moment it is armed, like the two-cycle captures, with a one-instruction program whose inputs start at
    //GPIO0. Every sample then holds the trigger output (GPIO0) and input (GPIO1) with the channels. The trigger
    //is any of Edge, Complex or Fast, in a state machine of its own that raises GPIO0, as Complex and Fast do;
    //the board loops GPIO0 to GPIO1, whose rising edge interrupts the CPU, which lets the ring run on for the
    //post-trigger samples and then stops it. GetBuffer finds the trigger in the data: the first sample with GPIO1
    //set, then back to where the trigger's own edge or pattern began, so its place does not depend on the
    //trigger's delays (F62). The samples are GPIO0 upwards, so 8-channel mode holds channels 1-6 and 16-channel
    //mode 1-14.

    //Bad channel mode or channels?
    uint32_t maxSamples = validateCaptureRequest(captureMode, capturePins, capturePinCount);

    if(maxSamples == 0)
        return false;

    //A channel's pin must be within the mode's width, the samples starting at GPIO0
    uint32_t modeBits = captureMode == MODE_8_CHANNEL ? 8 : (captureMode == MODE_16_CHANNEL ? 16 : 32);

    for(uint8_t i = 0; i < capturePinCount; i++)
        if(pinMap[capturePins[i]] >= modeBits)
            return false;

    //Too many or too few samples requested? The ring also holds what is written while the CPU stops it. Each
    //length is checked on its own, so that a huge one cannot wrap the sum (F39)
    uint32_t usable = maxSamples - HISTORY_RESERVE;

    if(postLength < 1 || preLength > usable || postLength > usable || preLength + postLength > usable)
        return false;

    //The ring's DMA must write every word as it comes, with no slack to catch up after a stall, and at a word a
    //cycle it fell behind on every capture (2026-12-20, 24 channels: 0 of 6 at 400 MS/s, 2 of 6 at 333 MS/s; 6 of
    //6 at 266.7 MS/s and below). So at most a word every second cycle: 24-channel samples, a word each, at up to
    //half the system clock; 8- and 16-channel ones, packed 4 or 2 to the word (I17), at up to the system clock.
    //The trigger interrupt waits for the post-trigger samples, so they must come within HISTORY_MAX_POST_US
    uint32_t maxFreq = captureMode == MODE_24_CHANNEL ? clock_get_hz(clk_sys) / 2 : clock_get_hz(clk_sys);

    if(freq == 0 || freq > maxFreq || !clockDividerFits(captureClockDivider(freq, 1)))
        return false;

    if((uint64_t)(postLength + HISTORY_STOP_MARGIN) * 1000000u > (uint64_t)HISTORY_MAX_POST_US * freq)
        return false;

    //Bad trigger? An edge's channel must be a channel, or the trigger input itself rising (I20); a pattern must
    //fit in its channels (F3)
    bool external = triggerKind == HISTORY_TRIGGER_EDGE && triggerPinBase == MAX_CHANNELS;

    if(triggerKind == HISTORY_TRIGGER_EDGE)
    {
        if(triggerPinBase > MAX_CHANNELS || triggerValue > 1 || (external && triggerValue != 0))
            return false;
    }
    else
    {
        uint8_t maxCount = triggerKind == HISTORY_TRIGGER_FAST ? 5 : 16;

        if(triggerPinBase > 15 || triggerPinCount > maxCount || triggerPinCount < 1 || triggerPinCount + triggerPinBase > 16 ||
           triggerValue >= (1u << triggerPinCount))
            return false;
    }

    //Clear capture buffer (to avoid sending bad data if the trigger happens before the presamples are filled)
    memset(captureBuffer, 0, sizeof(captureBuffer));

    //Store info about the capture
    lastPreSize = preLength;
    lastPostSize = postLength;
    lastLoopCount = 0;
    lastCapturePinCount = capturePinCount;
    lastCaptureComplexFast = true;
    lastTriggerPinInverted = false;
    lastCaptureMode = captureMode;
    lastHistoryTriggerPinCount = triggerKind == HISTORY_TRIGGER_EDGE ? 1 : triggerPinCount;
    historyValidPre = 0;
    historyExternal = external;

    //A history capture takes no timestamps; without this a previous measured capture's would be sent (F7)
    timestampIndex = 0;

    //Clear capture status and process flags, and set the capture type, before the hardware starts: a
    //capture that completes within a few cycles would otherwise have its completion overwritten (F15)
    captureFinished = false;
    captureProcessed = false;
    lastStartMicros = time_us_32();
    lastCaptureType = CAPTURE_TYPE_HISTORY;

    //Map channels to pins
    for(uint8_t i = 0; i < capturePinCount; i++)
        lastCapturePins[i] = pinMap[capturePins[i]];

    //Store trigger info. Its pin is not inverted (the edge program waits for either level), but disable_gpios
    //clears the inversion of lastTriggerPin, so it must be a real pin
    triggerPinBase = pinMap[triggerPinBase];
    lastTriggerPinBase = triggerPinBase;
    lastTriggerPin = triggerPinBase;

    //Its condition in the samples, which run from GPIO0: an edge's active level (its pin is not inverted), or
    //the pattern. The trigger input itself (I20) has none before it: the trigger is where the input rose
    setTriggerCondition(0, modeBits, triggerPinBase, lastHistoryTriggerPinCount,
                        triggerKind == HISTORY_TRIGGER_EDGE ? (triggerValue ? 0 : 1) : triggerValue);

    if(external)
        triggerConditionKnown = false;

    //One state machine cycle per sample
    float clockDiv = captureClockDivider(freq, 1);

    //The PIO units: the Fast trigger's jump table fills a whole PIO, so its capture runs in the other, as
    //StartCaptureFast's does
    triggerPIO = pio0;
    capturePIO = triggerKind == HISTORY_TRIGGER_FAST ? pio1 : pio0;

    pio_clear_instruction_memory(pio0);

    //Configure 24 + 2 IO's to be used by the PIO (24 channels + 2 trigger pins). Triggered by the trigger input
    //itself (I20), the board drives nothing: the trigger output, the same line as the input, stays an input, for
    //the chained master to drive
    if(external)
        gpio_init(COMPLEX_TRIGGER_OUT_PIN);
    else
        pio_gpio_init(triggerPIO, COMPLEX_TRIGGER_OUT_PIN);

    pio_gpio_init(capturePIO, COMPLEX_TRIGGER_IN_PIN);

    for(uint8_t i = 0; i < 24; i++)
        pio_gpio_init(capturePIO, pinMap[i]);

    //Capture state machine: inputs from GPIO0, the mode's width a sample, shifted right into 32-bit pushes so
    //that the first sample of each push is its lowest bits, the first in memory (I17); the RX FIFO joined to its
    //8 entries to ride over the DMA's hand-overs between the ring's channels
    historySamplesPerWord = 32 / modeBits;
    HISTORY_CAPTURE_program_instructions[0] = 0x4000 | (modeBits & 0x1f);

    sm_Capture = pio_claim_unused_sm(capturePIO, true);
    pio_sm_clear_fifos(capturePIO, sm_Capture);
    pio_sm_restart(capturePIO, sm_Capture);
    captureOffset = pio_add_program(capturePIO, &HISTORY_CAPTURE_program);

    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    pio_sm_config smConfig = pio_get_default_sm_config();
    sm_config_set_wrap(&smConfig, captureOffset, captureOffset);
    sm_config_set_in_pins(&smConfig, 0);
    sm_config_set_clkdiv(&smConfig, clockDiv);
    sm_config_set_in_shift(&smConfig, true, true, 32);
    sm_config_set_fifo_join(&smConfig, PIO_FIFO_JOIN_RX);
    pio_sm_init(capturePIO, sm_Capture, captureOffset, &smConfig);

    //Trigger state machine, at full speed, driving the trigger output; none when triggered by the trigger input
    //itself (I20)
    if(!external)
    {
        sm_Trigger = pio_claim_unused_sm(triggerPIO, true);
        pio_sm_clear_fifos(triggerPIO, sm_Trigger);
        pio_sm_restart(triggerPIO, sm_Trigger);

        uint triggerStart;

        if(triggerKind == HISTORY_TRIGGER_EDGE)
        {
            //Rising: the line low, then high; falling (a value of 1): high, then low
            HISTORY_EDGE_TRIGGER_program_instructions[1] = triggerValue ? 0x20a0 : 0x2020;
            HISTORY_EDGE_TRIGGER_program_instructions[2] = triggerValue ? 0x2020 : 0x20a0;
            historyTriggerProgram = &HISTORY_EDGE_TRIGGER_program;
            triggerOffset = pio_add_program(triggerPIO, historyTriggerProgram);
            smConfig = pio_get_default_sm_config();
            sm_config_set_wrap(&smConfig, triggerOffset, triggerOffset + HISTORY_EDGE_TRIGGER_program.length - 1);
            triggerStart = triggerOffset;
        }
        else if(triggerKind == HISTORY_TRIGGER_COMPLEX)
        {
            //Modify trigger program to use the correct pins
            COMPLEX_TRIGGER_program_instructions[5] = 0x6040 | triggerPinCount;
            historyTriggerProgram = &COMPLEX_TRIGGER_program;
            triggerOffset = pio_add_program(triggerPIO, historyTriggerProgram);
            smConfig = COMPLEX_TRIGGER_program_get_default_config(triggerOffset);
            sm_config_set_in_shift(&smConfig, false, false, 0); //Trigger shifts left to right
            triggerStart = triggerOffset;
        }
        else
        {
            //Started at an instruction that does not match the pattern (F9)
            uint8_t first = create_fast_trigger_program(triggerValue, triggerPinCount);
            historyTriggerProgram = &FAST_TRIGGER_program;
            triggerOffset = pio_add_program(triggerPIO, historyTriggerProgram);
            smConfig = FAST_TRIGGER_program_get_default_config(triggerOffset);
            sm_config_set_sideset_pins(&smConfig, COMPLEX_TRIGGER_OUT_PIN); //Trigger output is a side pin
            triggerStart = triggerOffset + first;
        }

        pio_sm_set_consecutive_pindirs(triggerPIO, sm_Trigger, triggerPinBase, lastHistoryTriggerPinCount, false);
        pio_sm_set_consecutive_pindirs(triggerPIO, sm_Trigger, COMPLEX_TRIGGER_OUT_PIN, 1, true);
        sm_config_set_in_pins(&smConfig, triggerPinBase); //Trigger input starts at pin base
        sm_config_set_set_pins(&smConfig, COMPLEX_TRIGGER_OUT_PIN, 1); //Trigger output is a set pin
        sm_config_set_clkdiv(&smConfig, 1); //Trigger always runs at max speed
        pio_sm_init(triggerPIO, sm_Trigger, triggerStart, &smConfig);

        //The trigger output low before anything watches the trigger input, which follows it through the board
        pio_sm_set_pins_with_mask(triggerPIO, sm_Trigger, 0, 1u << COMPLEX_TRIGGER_OUT_PIN);
        busy_wait_us(1);
    }

    //Configure DMA's: a 32-bit word per transfer in every mode, the samples packed (I17)
    configureRingDMAs(DMA_SIZE_32, CAPTURE_BUFFER_SIZE / 4);

    //No priority for the DMA: at the blast rate the ring reads the PIO and writes memory on every cycle for as long
    //as the capture is armed, and the CPU must still reach the USB controller and the timer, and the PIO to stop
    //the capture, which a drain channel reading it at full priority held off for 0.67 s (see configureBlastDMA).
    //A ring that then falls behind stalls the state machine, which the overrun flag reports (I3). abort_DMAs
    //restores the priority
    bus_ctrl_hw->priority = 0;

    //Sampling starts
    pio_sm_set_enabled(capturePIO, sm_Capture, true);

    //Then the trigger interrupt, the trigger input rising: only once the ring runs, since the interrupt waits for
    //it. An edge latched while the pins were set up is cleared as it is enabled
    gpio_set_irq_enabled_with_callback(COMPLEX_TRIGGER_IN_PIN, GPIO_IRQ_EDGE_RISE, true, history_trigger_callback);

    //A hang from here until the capture ends restarts the board rather than needing it unplugged
    watchdog_enable(HISTORY_WATCHDOG_MS, true);

    //Then the trigger, if it has a program
    if(!external)
        pio_sm_set_enabled(triggerPIO, sm_Trigger, true);

    //The Complex trigger program waits for its value
    if(triggerKind == HISTORY_TRIGGER_COMPLEX)
        pio_sm_put_blocking(triggerPIO, sm_Trigger, triggerValue);

    //We're done
    return true;
}

//Finds a history capture's trigger in its raw samples, ending at tail in a ring of maxSize (I16), and
//returns the index of the last sample to send, the post-trigger samples after it; or CAPTURE_TAIL_UNKNOWN if
//there is no trigger to be found (F2). Sets historyValidPre.
static uint32_t historyPlaceTrigger(uint32_t tail, uint32_t maxSize)
{
    uint32_t inputBit = 1u << COMPLEX_TRIGGER_IN_PIN;
    uint32_t written = ringWrapped ? maxSize : tail + 1;

    //The trigger input is set from when the trigger program fired to the end: walk back along that run
    uint32_t trigger = tail;
    uint32_t run = 1;

    //Triggered by the trigger input itself (I20), the line is the chained master's, which lets it go when its own
    //capture ends; this board can end a few samples later, by its interrupt's latency or a longer post-trigger count.
    //So the last samples may show it low: step back over them to where it was last high, within the post-trigger
    //samples and the stop margin
    if(historyExternal)
    {
        uint32_t limit = lastPostSize + HISTORY_STOP_MARGIN;

        while(run < written && run <= limit && !(rawSample(trigger) & inputBit))
        {
            trigger = trigger == 0 ? maxSize - 1 : trigger - 1;
            run++;
        }
    }

    if(!(rawSample(trigger) & inputBit))
        return CAPTURE_TAIL_UNKNOWN;

    while(run < written && (rawSample(trigger == 0 ? maxSize - 1 : trigger - 1) & inputBit))
    {
        trigger = trigger == 0 ? maxSize - 1 : trigger - 1;
        run++;
    }

    //Set throughout a ring that has wrapped: where it began was overwritten
    if(run == maxSize)
        return CAPTURE_TAIL_UNKNOWN;

    //The trigger's own edge or pattern came a few samples before its program raised the output. If its channels
    //are in the samples, look back for the latest sample showing it, then back to where that began
    uint32_t inputOffset = 0;

    if(triggerConditionKnown)
    {
        uint32_t before = written - run;
        uint32_t limit = before < HISTORY_REFINE_WINDOW ? before : HISTORY_REFINE_WINDOW;
        bool cut = false;
        uint32_t back = conditionStartBack(trigger, limit, maxSize, &cut);

        if(back != TRIGGER_NOT_SEEN)
        {
            trigger = (trigger + maxSize - back) % maxSize;
            run += back;
            inputOffset = back;
        }
    }

    //The post-trigger samples must all have been written; the pre-trigger ones are those before the trigger
    if(run < lastPostSize)
        return CAPTURE_TAIL_UNKNOWN;

    uint32_t before = written - run;
    historyValidPre = before < lastPreSize ? before : lastPreSize;

    //Where the trigger input rose, after the trigger: chained boards all record that line, so it lines them up (I20)
    historyInputOffset = (int32_t)inputOffset;

    return (trigger + lastPostSize - 1) % maxSize;
}

#endif

void __not_in_flash_func(sysTickRoll)()
{
    systickLoops++;
}

#if defined(BUILD_PICO_2)
    #define SYSTICK_PENDING_BIT M33_ICSR_PENDSTSET_BITS
#else
    #define SYSTICK_PENDING_BIT M0PLUS_ICSR_PENDSTSET_BITS
#endif

void __not_in_flash_func(loopEndHandler)()
{
    //This NMI can preempt the SysTick handler: if SysTick has wrapped but its handler has not yet
    //counted the wrap, the counter has restarted while systickLoops is one short, and the stamp would
    //be 2^24 ticks out (F17). So take the counter together with the pending state, rereading both if
    //the wrap fell between them, and count a pending wrap here.
    uint32_t pending;
    uint32_t counter;

    do
    {
        pending = scb_hw->icsr & SYSTICK_PENDING_BIT;
        counter = systick_hw->cvr;
    } while(pending != (scb_hw->icsr & SYSTICK_PENDING_BIT));

    uint32_t loops = systickLoops + (pending ? 1 : 0);

    //Save timestamp (loops shifted as unsigned: an int shift is undefined from 128 loops on), and the wraps above its 8
    //bits apart (F64)
    loopTimestampHigh[timestampIndex] = loops >> 8;
    loopTimestamp[timestampIndex++] = counter | ((loops & 0xFF) << 24);
    //Clear PIO interrupt
    capturePIO->irq = (1u << 1);
}

bool StartCaptureBlast(uint32_t freq, uint32_t length, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode)
{
    //Bad channel mode or channels?
    uint32_t maxSamples = validateCaptureRequest(captureMode, capturePins, capturePinCount);

    if(maxSamples == 0)
        return false;

    //Too many or no samples requested?
    if(length < 1 || length > maxSamples)
        return false;

    //Frequency too high, or one the divider cannot make (F13)?
    if(freq == 0 || freq > MAX_BLAST_FREQ || !clockDividerFits(captureClockDivider(freq, 1)))
        return false;

    //Incorrect trigger pin?
    if(triggerPin > MAX_CHANNELS)
        return false;

    //Clear capture buffer (to avoid sending bad data if the trigger happens before the presamples are filled)
    memset(captureBuffer, 0, sizeof(captureBuffer));

    //Store info about the capture
    lastPreSize = 0;
    lastPostSize = length;
    lastLoopCount = 0;
    lastCapturePinCount = capturePinCount;
    lastCaptureComplexFast = false;
    lastCaptureMode = captureMode;

    //A blast takes no timestamps; without this a previous measured capture's would be sent (F7)
    timestampIndex = 0;

    //Clear capture status and process flags, and set the capture type, before the hardware starts: a
    //capture that completes within a few cycles would otherwise have its completion overwritten (F15)
    captureFinished = false;
    captureProcessed = false;
    lastStartMicros = time_us_32();
    lastCaptureType = CAPTURE_TYPE_BLAST;

    //Map channels to pins
    for(uint8_t i = 0; i < capturePinCount; i++)
        lastCapturePins[i] = pinMap[capturePins[i]];

    //Store trigger info
    triggerPin = pinMap[triggerPin];
    lastTriggerPin = triggerPin;

    //Calculate clock divider based on frequency, in blast mode it is a 1:1 clock
    float clockDiv = captureClockDivider(freq, 1);
    
    //Store the PIO unit and clear program memory
    capturePIO = pio0;
    pio_clear_instruction_memory(capturePIO);

    //Configure capture SM
    sm_Capture = pio_claim_unused_sm(capturePIO, true);
    pio_sm_clear_fifos(capturePIO, sm_Capture);
    pio_sm_restart(capturePIO, sm_Capture);

    //Load program
    captureOffset = pio_add_program(capturePIO, &BLAST_CAPTURE_program);

    //Configure capture pins
    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    for(uint8_t i = 0; i < 24; i++)
        pio_gpio_init(capturePIO, pinMap[i]);
    
    //Configure trigger pin
    pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, triggerPin, 1, false);
    pio_gpio_init(capturePIO, triggerPin);

    //The program triggers on a falling edge, so a rising-edge capture inverts the trigger pin;
    //GetBuffer inverts the pin's samples back
    if(!invertTrigger)
        gpio_set_inover(triggerPin, 1);

    lastTriggerPinInverted = !invertTrigger;

    //Configure state machines
    pio_sm_config smConfig = BLAST_CAPTURE_program_get_default_config(captureOffset);

    //Input starts at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per dword
    sm_config_set_in_shift(&smConfig, true, true, 0);

    //The program never pulls, so join the TX FIFO to the RX FIFO: 8 entries instead of 4 to ride out
    //a DMA stall, at one sample per clock (I3)
    sm_config_set_fifo_join(&smConfig, PIO_FIFO_JOIN_RX);

    //Configure trigger pin as JMP pin.
    sm_config_set_jmp_pin(&smConfig, triggerPin);

    //Disable state machine
    pio_sm_set_enabled(capturePIO, sm_Capture, false);

    //Initialize state machine
    pio_sm_init(capturePIO, sm_Capture, captureOffset, &smConfig);

    //Configure DMA's
    configureBlastDMA(captureMode, length);

    //Enable state machine
    pio_sm_set_enabled(capturePIO, sm_Capture, true);

    //We're done
    return true;
}

//Loads an Edge capture program into capturePIO. With burstEdges it is loaded as it is written, and each burst
//waits for the line to be inactive and then active. Without, the instruction that waits for the line to be
//inactive before a later burst (at inactiveWait) becomes the trigger's own test, "jmp pin POST_CAPTURE": a burst
//then starts on the level, at once if the line is still active, in the same cycles as upstream's program (U1)
static uint addSimpleCaptureProgram(const pio_program_t* program, uint inactiveWait, uint postCapture, bool burstEdges)
{
    if(burstEdges)
        return pio_add_program(capturePIO, program);

    uint16_t instructions[32];
    pio_program_t onLevel = *program;

    memcpy(instructions, program->instructions, program->length * sizeof(instructions[0]));
    instructions[inactiveWait] = pio_encode_jmp_pin(postCapture);

    //pio_add_program copies the instructions into the PIO's memory, so the local array may go
    onLevel.instructions = instructions;
    return pio_add_program(capturePIO, &onLevel);
}

bool StartCaptureSimple(uint32_t freq, uint32_t preLength, uint32_t postLength, uint8_t loopCount, uint8_t measureBursts, bool burstEdges, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode)
{
    //Bad channel mode or channels?
    uint32_t maxSamples = validateCaptureRequest(captureMode, capturePins, capturePinCount);

    if(maxSamples == 0)
        return false;

    //Too many or too few samples requested? Each length is checked on its own, so that a huge one
    //cannot wrap the total (F39): with postLength within the buffer, postLength * 256 cannot
    //overflow. The program counts postLength - 1, so it must be at least 1
    if(postLength < 1 || preLength > maxSamples || postLength > maxSamples || preLength + (postLength * (loopCount + 1)) > maxSamples)
        return false;

    //Frequency too high, or one the divider cannot make (F13)?
    if(freq == 0 || freq > MAX_FREQ || !clockDividerFits(captureClockDivider(freq, 2)))
        return false;

    //Incorrect trigger pin?
    if(triggerPin > MAX_CHANNELS)
        return false;

    //Measured bursts take loopCount + 2 stamps, and the stamp count is sent as one byte: more than
    //253 loops would wrap it (F5)
    if(measureBursts && loopCount > 253)
        return false;

    //Without bursts there is nothing to measure, and the measuring programs would wait forever on
    //their first stamp, whose handler is hooked only when there are bursts (F4)
    if(loopCount == 0)
        measureBursts = 0;

    //Clear capture buffer (to avoid sending bad data if the trigger happens before the presamples are filled)
    memset(captureBuffer, 0, sizeof(captureBuffer));

    //Store info about the capture
    lastPreSize = preLength;
    lastPostSize = postLength;
    lastLoopCount = loopCount;
    lastCapturePinCount = capturePinCount;
    lastCaptureComplexFast = false;
    lastCaptureMode = captureMode;

    //Clear capture status and process flags, and set the capture type, before the hardware starts: a
    //capture that completes within a few cycles would otherwise have its completion overwritten (F15)
    captureFinished = false;
    captureProcessed = false;
    lastStartMicros = time_us_32();
    lastCaptureType = CAPTURE_TYPE_SIMPLE;

    //Map channels to pins
    for(uint8_t i = 0; i < capturePinCount; i++)
        lastCapturePins[i] = pinMap[capturePins[i]];

    //Store trigger info, and its condition as the samples show it (I21): the pin set, since a falling-edge
    //capture inverts it
    triggerPin = pinMap[triggerPin];
    lastTriggerPin = triggerPin;
    setTriggerCondition(INPUT_PIN_BASE, rawSampleBits(captureMode), triggerPin, 1, 1);

    //Calculate clock divider based on frequency, it generates a clock 2x faster than the capture freequency
    float clockDiv = captureClockDivider(freq, 2);

    //Store the PIO unit and clear program memory
    capturePIO = pio0;
    pio_clear_instruction_memory(capturePIO);

    //Configure capture SM
    sm_Capture = pio_claim_unused_sm(capturePIO, true);
    pio_sm_clear_fifos(capturePIO, sm_Capture);
    pio_sm_restart(capturePIO, sm_Capture);

    //Load the program: both trigger on a rising edge, and a falling-edge capture inverts the trigger
    //pin below, as blast does, so that both edges are detected by the same code (I2)
    if(measureBursts)
    {
        simpleCaptureProgram = &POSITIVE_CAPTURE_MEASUREBURSTS_program;
        captureOffset = addSimpleCaptureProgram(simpleCaptureProgram, POSITIVE_CAPTURE_MEASUREBURSTS_offset_INNER_INACTIVE, POSITIVE_CAPTURE_MEASUREBURSTS_offset_POST_CAPTURE, burstEdges);
    }
    else
    {
        simpleCaptureProgram = &POSITIVE_CAPTURE_program;
        captureOffset = addSimpleCaptureProgram(simpleCaptureProgram, POSITIVE_CAPTURE_offset_INNER_INACTIVE, POSITIVE_CAPTURE_offset_POST_CAPTURE, burstEdges);
    }

    //Configure capture pins
    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    for(uint8_t i = 0; i < 24; i++)
        pio_gpio_init(capturePIO, pinMap[i]);

    //Configure trigger pin. The inversion must follow pio_gpio_init, which rewrites the pin's control
    //register; GetBuffer inverts the pin's samples back
    pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, triggerPin, 1, false);
    pio_gpio_init(capturePIO, triggerPin);

    if(invertTrigger)
        gpio_set_inover(triggerPin, 1);

    lastTriggerPinInverted = invertTrigger;

    //Configure state machines
    pio_sm_config smConfig = measureBursts?
                                POSITIVE_CAPTURE_MEASUREBURSTS_program_get_default_config(captureOffset) :
                                POSITIVE_CAPTURE_program_get_default_config(captureOffset);

    //Input starts at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to 2x required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per dword
    sm_config_set_in_shift(&smConfig, true, true, 0);

    //Configure trigger pin as JMP pin.
    sm_config_set_jmp_pin(&smConfig, triggerPin);

    //Configure interupt 0
    pio_interrupt_clear (capturePIO, 0);
    pio_set_irq0_source_enabled(capturePIO, pis_interrupt0, true);
    irq_set_exclusive_handler(PIO0_IRQ_0, simple_capture_completed);
    irq_set_enabled(PIO0_IRQ_0, true);

    //Set-up burst measure
    if(loopCount > 0 && measureBursts)
    {
        //Configure NMI to get capture timestamp
        pio_interrupt_clear (capturePIO, 1);
        pio_set_irq1_source_enabled(capturePIO, pis_interrupt1, true);
        //irq_set_exclusive_handler(PIO0_IRQ_1, loopEndHandler);
        irq_set_priority(PIO0_IRQ_1, 0);
        //irq_set_enabled(PIO0_IRQ_1, true);

        //syscfg_hw->proc0_nmi_mask = 1 << PIO0_IRQ_1;
        
#if defined(BUILD_PICO_2)
        EPPB->NMI_MASK0 = 1 << PIO0_IRQ_1;
#else
        syscfg_hw->proc0_nmi_mask = 1 << PIO0_IRQ_1;
#endif

        oldNMIHandler = exception_set_exclusive_handler(NMI_EXCEPTION, loopEndHandler);

        //Reset loop counter
        systickLoops = 0;

        //Enable systick
        oldSysTickHandler = exception_set_exclusive_handler(SYSTICK_EXCEPTION, sysTickRoll);
        systick_hw->rvr = 0x00FFFFFF;
        systick_hw->cvr = 0x00FFFFFF;
        systick_hw->csr = 0x7;

        burstsMeasured = true;
    }
    
    //Reset timestamp index
    timestampIndex = 0;

    //Initialize state machine
    pio_sm_init(capturePIO, sm_Capture, captureOffset, &smConfig);

    //Configure DMA's
    configureCaptureDMAs(captureMode);

    //Enable state machine
    pio_sm_set_enabled(capturePIO, sm_Capture, true);

    //Write loop count and capture length to post program to start the capture process
    pio_sm_put_blocking(capturePIO, sm_Capture, loopCount);
    pio_sm_put_blocking(capturePIO, sm_Capture, postLength - 1);

    //We're done
    return true;
}

bool IsCapturing()
{
    //If you need an explanation of this, you're a fool. :P
    return !captureFinished;
}

//Whether the last capture's state machine stalled on a full FIFO, so samples are missing (I3)
OVERRUN_STATE GetCaptureOverrun()
{
    return lastCaptureOverrun;
}

//The capture engine's part of the status block (I10), describing the samples GetBuffer returns
void GetCaptureStatus(CAPTURE_STATUS* status)
{
    status->overrun = lastCaptureOverrun;

    //Blast's and history's programs take a sample every state machine cycle, the others every other cycle
    status->samplePeriod256 = lastClkDiv256 * (lastCaptureType == CAPTURE_TYPE_BLAST || lastCaptureType == CAPTURE_TYPE_HISTORY ? 1 : 2);

    status->triggerIndex = lastPreSize;
    status->armedMicros = lastEndMicros - lastStartMicros;

    //Only GetBuffer sets lastTailUnknown, so it describes this capture only once GetBuffer has processed it
    status->tailUnknown = captureProcessed && lastTailUnknown;
    status->triggerNotFound = captureProcessed && lastTriggerNotFound;
    status->triggerInputOffset = captureProcessed ? historyInputOffset : -1;

    //Once the ring has wrapped, every pre-trigger sample asked for is real. Before that, only those
    //written before the trigger are, and the rest still hold the fill memset put there. lastTail is
    //the index of the last sample written, and a burst capture samples only before its first trigger
    //and during each burst
    //A history capture's are counted back from the trigger GetBuffer found in its data (I16)
    #ifdef SUPPORTS_COMPLEX_TRIGGER
    if(lastCaptureType == CAPTURE_TYPE_HISTORY)
        status->validPreSamples = historyValidPre;
    else
    #endif
    if(lastCaptureType == CAPTURE_TYPE_BLAST || ringWrapped)
        status->validPreSamples = lastPreSize;
    else
    {
        uint32_t written = lastTail + 1;
        uint32_t post = lastPostSize * (lastLoopCount + 1);
        uint32_t pre = written > post ? written - post : 0;
        status->validPreSamples = pre < lastPreSize ? pre : lastPreSize;
    }
}

//Tables that reorder a raw sample's bits into the order of the channels asked for, a byte of the sample at a time: the
//reordered sample is the OR of reorderTable[b][byte b of the raw sample] over its bytes (I18)
static uint32_t reorderTable[4][256];

//The reordering when its bits move by few different distances, as those of channels asked for in their own order do: each
//group of bits is moved by one rotation and a mask, for all the samples in a 32-bit word at once
#define REORDER_MAX_GROUPS 3

typedef struct _REORDER_GROUPS
{
    uint32_t count;
    uint32_t invert;                        //Raw bits to invert first
    uint32_t rotate[REORDER_MAX_GROUPS];    //Bits to the right, 0-31
    uint32_t mask[REORDER_MAX_GROUPS];      //The bits it gives, once moved
} REORDER_GROUPS;

static inline uint32_t reorderWord(const REORDER_GROUPS* groups, uint32_t v)
{
    uint32_t moved = 0;
    v ^= groups->invert;

    for(uint32_t g = 0; g < groups->count; g++)
        moved |= ((v >> groups->rotate[g]) | (v << ((32 - groups->rotate[g]) & 31))) & groups->mask[g];

    return moved;
}

//Reorders the whole samples in length bytes from data, in place, a word at a time where they are aligned
static void reorderRun(const REORDER_GROUPS* groups, uint8_t* data, uint32_t length, uint32_t bytesPerSample)
{
    uint8_t* end = data + length;

    //The masks are repeated for each sample in a word, so the lowest sample of a moved word is the sample moved
    while(data < end && ((uintptr_t)data & 3))
    {
        if(bytesPerSample == 1)
            *data = (uint8_t)reorderWord(groups, *data);
        else
            *(uint16_t*)data = (uint16_t)reorderWord(groups, *(uint16_t*)data);

        data += bytesPerSample;
    }

    uint32_t* word = (uint32_t*)data;
    uint32_t* lastWord = word + (uint32_t)(end - data) / 4;

    if(groups->count == 1)
    {
        //The commonest: channels from the first on, in their order
        uint32_t invert = groups->invert, rotate = groups->rotate[0], back = (32 - rotate) & 31, mask = groups->mask[0];

        for(; word < lastWord; word++)
        {
            uint32_t v = *word ^ invert;
            *word = ((v >> rotate) | (v << back)) & mask;
        }
    }
    else if(groups->count == 2)
    {
        //All 24 channels in their order: GPIO23 to 25 are not theirs, so the last three move further
        uint32_t invert = groups->invert, rotate0 = groups->rotate[0], back0 = (32 - rotate0) & 31, mask0 = groups->mask[0];
        uint32_t rotate1 = groups->rotate[1], back1 = (32 - rotate1) & 31, mask1 = groups->mask[1];

        for(; word < lastWord; word++)
        {
            uint32_t v = *word ^ invert;
            *word = (((v >> rotate0) | (v << back0)) & mask0) | (((v >> rotate1) | (v << back1)) & mask1);
        }
    }
    else
        for(; word < lastWord; word++)
            *word = reorderWord(groups, *word);

    for(data = (uint8_t*)word; data < end; data += bytesPerSample)
    {
        if(bytesPerSample == 1)
            *data = (uint8_t)reorderWord(groups, *data);
        else
            *(uint16_t*)data = (uint16_t)reorderWord(groups, *(uint16_t*)data);
    }
}

//Reorders count raw samples, from index start in a ring of maxSize, into channel order in place: the request's channel
//i to bit i, and the trigger pin's inversion undone. Bits that move by few different distances are moved a word at a time
//(REORDER_GROUPS); for others each byte is looked up in tables built for the capture, a few cycles a sample, where moving
//each channel's bit in turn took about a microsecond a sample for 24 channels (I18)
static void reorderSamples(uint32_t start, uint32_t count, uint32_t maxSize, uint8_t inputBase)
{
    uint32_t bytesPerSample = lastCaptureMode == MODE_8_CHANNEL ? 1 : (lastCaptureMode == MODE_16_CHANNEL ? 2 : 4);

    //If the trigger pin's input was inverted (a rising-edge blast or a falling-edge simple capture), invert its samples
    //back (not for the external trigger, which is below INPUT_PIN_BASE and so is not in the samples, nor for a pin beyond
    //the sample's width: its bit would be the next sample's, where a word of them is moved at once)
    uint32_t invertMask = 0;

    if(lastTriggerPinInverted && lastTriggerPin >= inputBase && (uint32_t)(lastTriggerPin - inputBase) < bytesPerSample * 8)
        invertMask = 1u << (lastTriggerPin - inputBase);

    //One for each sample in a word
    uint32_t repeat = bytesPerSample == 1 ? 0x01010101u : (bytesPerSample == 2 ? 0x00010001u : 1u);
    REORDER_GROUPS groups = { .count = 0, .invert = invertMask * repeat };
    bool grouped = true;

    for(uint8_t pin = 0; pin < lastCapturePinCount && grouped; pin++)
    {
        uint32_t raw = (uint32_t)(lastCapturePins[pin] - inputBase);

        if(raw >= bytesPerSample * 8)
            continue;

        uint32_t rotate = (raw - pin) & 31;
        uint32_t g = 0;

        while(g < groups.count && groups.rotate[g] != rotate)
            g++;

        if(g == groups.count)
        {
            grouped = g < REORDER_MAX_GROUPS;

            if(!grouped)
                break;

            groups.rotate[g] = rotate;
            groups.mask[g] = 0;
            groups.count++;
        }

        groups.mask[g] |= (1u << pin) * repeat;
    }

    if(grouped)
    {
        //Every bit already where it belongs, and none to clear?
        if(groups.count == 1 && groups.rotate[0] == 0 && groups.mask[0] == 0xFFFFFFFFu && groups.invert == 0)
            return;

        uint32_t beforeEnd = count < maxSize - start ? count : maxSize - start;
        reorderRun(&groups, captureBuffer + start * bytesPerSample, beforeEnd * bytesPerSample, bytesPerSample);
        reorderRun(&groups, captureBuffer, (count - beforeEnd) * bytesPerSample, bytesPerSample);
        return;
    }

    //Raw bit r is the pin inputBase + r. A channel whose pin is beyond the sample's width reads 0, as before
    memset(reorderTable, 0, bytesPerSample * sizeof(reorderTable[0]));

    for(uint8_t pin = 0; pin < lastCapturePinCount; pin++)
    {
        uint32_t raw = (uint32_t)(lastCapturePins[pin] - inputBase);

        if(raw >= bytesPerSample * 8)
            continue;

        for(uint32_t value = 0; value < 256; value++)
            if(value & (1u << (raw & 7)))
                reorderTable[raw >> 3][value] |= 1u << pin;
    }

    uint32_t pos = start;

    switch(lastCaptureMode)
    {
        case MODE_24_CHANNEL:
            {
                uint32_t* buffer = (uint32_t*)captureBuffer;

                for(uint32_t i = 0; i < count; i++)
                {
                    uint32_t v = buffer[pos] ^ invertMask;
                    buffer[pos] = reorderTable[0][v & 0xFF] | reorderTable[1][(v >> 8) & 0xFF] | reorderTable[2][(v >> 16) & 0xFF] | reorderTable[3][v >> 24];

                    if(++pos >= maxSize)
                        pos = 0;
                }
            }
            break;
        case MODE_16_CHANNEL:
            {
                uint16_t* buffer = (uint16_t*)captureBuffer;

                for(uint32_t i = 0; i < count; i++)
                {
                    uint32_t v = buffer[pos] ^ invertMask;
                    buffer[pos] = (uint16_t)(reorderTable[0][v & 0xFF] | reorderTable[1][(v >> 8) & 0xFF]);

                    if(++pos >= maxSize)
                        pos = 0;
                }
            }
            break;
        case MODE_8_CHANNEL:
            {
                uint8_t* buffer = (uint8_t*)captureBuffer;

                for(uint32_t i = 0; i < count; i++)
                {
                    uint32_t v = buffer[pos] ^ invertMask;
                    buffer[pos] = (uint8_t)reorderTable[0][v & 0xFF];

                    if(++pos >= maxSize)
                        pos = 0;
                }
            }
            break;
    }
}

uint8_t* GetBuffer(uint32_t* bufferSize, uint32_t* firstSample, CHANNEL_MODE* captureMode)
{
    //Compute total sample count
    uint32_t totalSamples = lastPreSize + (lastPostSize * (lastLoopCount + 1));

    //If we don't have processed the buffer...
    if(!captureProcessed)
    {
        uint32_t maxSize;

        switch(lastCaptureMode)
        {
            case MODE_8_CHANNEL:
                maxSize = CAPTURE_BUFFER_SIZE;
                break;
            case MODE_16_CHANNEL:
                maxSize = CAPTURE_BUFFER_SIZE / 2;
                break;
            case MODE_24_CHANNEL:
                maxSize = CAPTURE_BUFFER_SIZE / 4;
                break;
        }

        //The pin at bit 0 of the raw samples: GPIO0 for a history capture, whose trigger is in its data and places
        //its samples (I16); INPUT_PIN_BASE for the others
        uint8_t inputBase = INPUT_PIN_BASE;

        //Set only by a history capture whose trigger is placed (I20)
        historyInputOffset = -1;

        #ifdef SUPPORTS_COMPLEX_TRIGGER
        if(lastCaptureType == CAPTURE_TYPE_HISTORY)
        {
            inputBase = 0;

            if(lastTail < maxSize)
                lastTail = historyPlaceTrigger(lastTail, maxSize);
        }
        #endif

        //An Edge, Complex or Fast capture's trigger where its condition began, if the host asked (I21). The
        //request was refused with bursts or Blast, so there is one trigger, with samples before it
        if(findTrigger && lastLoopCount == 0 && lastTail < maxSize &&
           (lastCaptureType == CAPTURE_TYPE_SIMPLE || lastCaptureType == CAPTURE_TYPE_COMPLEX || lastCaptureType == CAPTURE_TYPE_FAST))
            lastTail = placeFoundTrigger(lastTail, maxSize);

        //Calculate start position. A tail find_capture_tail could not find (CAPTURE_TAIL_UNKNOWN), or any outside
        //the buffer, places nothing: then no samples are processed or sent, rather than memory indexed with it (F2)
        lastTailUnknown = lastTail >= maxSize;

        if(lastTailUnknown)
        {
            lastStartPosition = 0;
            totalSamples = 0;
        }
        else
            lastStartPosition = captureStartPosition(lastTail, totalSamples, maxSize);

        //Sort channels (reorder captured bits based on the channels requested)
        reorderSamples(lastStartPosition, totalSamples, maxSize, inputBase);

        captureProcessed = true;
    }
    //Return data
    *captureMode = lastCaptureMode;
    *bufferSize = lastTailUnknown ? 0 : totalSamples;
    *firstSample = lastStartPosition;
    return captureBuffer;
}

volatile uint32_t* GetTimestamps(uint8_t* length)
{
    *length = timestampIndex;
    return loopTimestamp;
}

volatile uint32_t* GetTimestampsHigh()
{
    return loopTimestampHigh;
}