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
//stalled, and sporadically at 1 + 1/256 and 1 + 2/256. It never was at 380 MS/s (1 + 13/256) or
//below. 1 + 16/256 (about 376 MS/s at 400 MHz) leaves a margin over the steps where it was.
#define BLAST_OVERRUN_KNOWN_MIN_CLKDIV_256 (256 + 16)

//Static information of the current capture
static bool captureFinished;
static bool captureProcessed;

//NEW//
static volatile uint32_t loopTimestamp[256];
static volatile uint8_t timestampIndex;
static volatile uint8_t systickLoops;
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

    //Add a delay in case the transfer is still in progress (just a safety measure, should not happen)
    //This is a massive delay in comparison to the needs of the DMA channel, but hey, 5ms is not going to be noticed anywhere :D
    busy_wait_ms(5);

    //Which DMA channel is busy (in the middle of a transfer), and how far it has got; CAPTURE_TAIL_UNKNOWN if
    //neither is, which GetBuffer then refuses (F2)
    bool busy0 = dma_channel_is_busy(dmaPingPong0);
    bool busy1 = dma_channel_is_busy(dmaPingPong1);

    return captureTailFromDMA(transferCount, busy0, dma_channel_hw_addr(dmaPingPong0)->transfer_count,
                              busy1, dma_channel_hw_addr(dmaPingPong1)->transfer_count);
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

//Configure the two DMA channels
void configureCaptureDMAs(CHANNEL_MODE channelMode)
{

    enum dma_channel_transfer_size transferSize;
    dma_channel_config dmaPingPong0Config;
    dma_channel_config dmaPingPong1Config;

    switch(channelMode)
    {
        case MODE_8_CHANNEL:
            transferSize = DMA_SIZE_8;
            transferCount = CAPTURE_BUFFER_SIZE;
            break;
        case MODE_16_CHANNEL:
            transferSize = DMA_SIZE_16;
            transferCount = CAPTURE_BUFFER_SIZE / 2;
            break;
        case MODE_24_CHANNEL:
            transferSize = DMA_SIZE_32;
            transferCount = CAPTURE_BUFFER_SIZE / 4;
            break;
    }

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

    //Store trigger info
    triggerPinBase = pinMap[triggerPinBase];
    lastTriggerPinBase = triggerPinBase;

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
    captureOffset = pio_add_program(capturePIO, &FAST_CAPTURE_program);

    //Modified for the W
    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    //Configure state machines
    pio_sm_config smConfig = FAST_CAPTURE_program_get_default_config(captureOffset);

    //Inputs start at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to 2x required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per 29 bits
    sm_config_set_in_shift(&smConfig, false, true, 29);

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

    //Store trigger info
    triggerPinBase = pinMap[triggerPinBase];
    lastTriggerPinBase = triggerPinBase;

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
    captureOffset = pio_add_program(capturePIO, &COMPLEX_CAPTURE_program);

    for(int i = 0; i < 24; i++)
        pio_sm_set_consecutive_pindirs(capturePIO, sm_Capture, pinMap[i], 1, false);

    //Configure state machines
    pio_sm_config smConfig = COMPLEX_CAPTURE_program_get_default_config(captureOffset);

    //Inputs start at pin INPUT_PIN_BASE
    sm_config_set_in_pins(&smConfig, INPUT_PIN_BASE);

    //Set clock to 2x required frequency
    sm_config_set_clkdiv(&smConfig, clockDiv);

    //Autopush per 29 bits
    sm_config_set_in_shift(&smConfig, false, true, 29);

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

    uint32_t loops = (uint32_t)systickLoops + (pending ? 1 : 0);

    //Save timestamp (loops shifted as unsigned: an int shift is undefined from 128 loops on)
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

bool StartCaptureSimple(uint32_t freq, uint32_t preLength, uint32_t postLength, uint8_t loopCount, uint8_t measureBursts, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode)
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

    //Store trigger info
    triggerPin = pinMap[triggerPin];
    lastTriggerPin = triggerPin;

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
        simpleCaptureProgram = &POSITIVE_CAPTURE_MEASUREBURSTS_program;
    else
        simpleCaptureProgram = &POSITIVE_CAPTURE_program;

    captureOffset = pio_add_program(capturePIO, simpleCaptureProgram);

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

    //Blast's program takes a sample every state machine cycle, the others every other cycle
    status->samplePeriod256 = lastClkDiv256 * (lastCaptureType == CAPTURE_TYPE_BLAST ? 1 : 2);

    status->triggerIndex = lastPreSize;
    status->armedMicros = lastEndMicros - lastStartMicros;

    //Only GetBuffer sets lastTailUnknown, so it describes this capture only once GetBuffer has processed it
    status->tailUnknown = captureProcessed && lastTailUnknown;

    //Once the ring has wrapped, every pre-trigger sample asked for is real. Before that, only those
    //written before the trigger are, and the rest still hold the fill memset put there. lastTail is
    //the index of the last sample written, and a burst capture samples only before its first trigger
    //and during each burst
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

        uint32_t currentPos = lastStartPosition;

        switch(lastCaptureMode)
        {
            case MODE_24_CHANNEL:
                {
                    uint32_t oldValue;
                    uint32_t newValue;
                    uint32_t* buffer = (uint32_t*)captureBuffer;
                    uint8_t lastPin = 0;
                    uint32_t invertMask = 0;

                    //If the trigger pin's input was inverted (a rising-edge blast or a falling-edge simple capture), invert
                    //its samples back (not for the external trigger, which is below INPUT_PIN_BASE and so is not in the samples)
                    if(lastTriggerPinInverted && lastTriggerPin >= INPUT_PIN_BASE)
                        invertMask = 1 << (lastTriggerPin - INPUT_PIN_BASE);

                    //Sort channels
                    //(reorder captured bits based on the channels requested)
                    for(uint32_t buc = 0; buc < totalSamples; buc++)
                    {
                        oldValue = buffer[currentPos]; //Store current value
                        newValue = 0; //New value
                        
                        //Invert the trigger pin's samples back if its input was inverted (the mask is 0 otherwise)
                        oldValue ^= invertMask;

                        for(int pin = 0; pin < lastCapturePinCount; pin++) //For each captured channel...
                        {
                            lastPin = lastCapturePins[pin] - INPUT_PIN_BASE;
                            newValue |= (((oldValue & (1 << lastPin))) >> lastPin) << pin; //Place channel data in the correct bit
                        }

                        //Update value in the buffer
                        buffer[currentPos++] = newValue;
                        //If we reached the end of the buffer, wrap around
                        if(currentPos >= maxSize)
                            currentPos = 0;
                    }
                }
                break;
            case MODE_16_CHANNEL:
                {
                    uint16_t oldValue;
                    uint16_t newValue;
                    uint16_t* buffer = (uint16_t*)captureBuffer;
                    uint8_t lastPin = 0;
                    uint16_t invertMask = 0;

                    //If the trigger pin's input was inverted (a rising-edge blast or a falling-edge simple capture), invert
                    //its samples back (not for the external trigger, which is below INPUT_PIN_BASE and so is not in the samples)
                    if(lastTriggerPinInverted && lastTriggerPin >= INPUT_PIN_BASE)
                        invertMask = 1 << (lastTriggerPin - INPUT_PIN_BASE);

                    //Sort channels
                    //(reorder captured bits based on the channels requested)
                    for(uint32_t buc = 0; buc < totalSamples; buc++)
                    {
                        oldValue = buffer[currentPos]; //Store current value
                        newValue = 0; //New value
                        
                        //Invert the trigger pin's samples back if its input was inverted (the mask is 0 otherwise)
                        oldValue ^= invertMask;

                        for(int pin = 0; pin < lastCapturePinCount; pin++) //For each captured channel...
                        {
                            lastPin = lastCapturePins[pin] - INPUT_PIN_BASE;
                            newValue |= (((oldValue & (1 << lastPin))) >> lastPin) << pin; //Place channel data in the correct bit
                        }

                        //Update value in the buffer
                        buffer[currentPos++] = newValue;
                        //If we reached the end of the buffer, wrap around
                        if(currentPos >= maxSize)
                            currentPos = 0;
                    }
                }
                break;
            case MODE_8_CHANNEL:
                {
                    uint8_t oldValue;
                    uint8_t newValue;
                    uint8_t* buffer = (uint8_t*)captureBuffer;
                    uint8_t lastPin = 0;
                    uint8_t invertMask = 0;

                    //If the trigger pin's input was inverted (a rising-edge blast or a falling-edge simple capture), invert
                    //its samples back (not for the external trigger, which is below INPUT_PIN_BASE and so is not in the samples)
                    if(lastTriggerPinInverted && lastTriggerPin >= INPUT_PIN_BASE)
                        invertMask = 1 << (lastTriggerPin - INPUT_PIN_BASE);

                    //Sort channels
                    //(reorder captured bits based on the channels requested)
                    for(uint32_t buc = 0; buc < totalSamples; buc++)
                    {
                        oldValue = buffer[currentPos]; //Store current value

                        //Invert the trigger pin's samples back if its input was inverted (the mask is 0 otherwise)
                        oldValue ^= invertMask;

                        newValue = 0; //New value

                        for(int pin = 0; pin < lastCapturePinCount; pin++) //For each captured channel...
                        {
                            lastPin = lastCapturePins[pin] - INPUT_PIN_BASE;
                            newValue |= (((oldValue & (1 << lastPin))) >> lastPin) << pin; //Place channel data in the correct bit
                        }

                        //Update value in the buffer
                        buffer[currentPos++] = newValue;
                        //If we reached the end of the buffer, wrap around
                        if(currentPos >= maxSize)
                            currentPos = 0;
                    }
                }
                break;
        }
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