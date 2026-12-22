#include "LogicAnalyzer_Board_Settings.h"
#ifndef __ANALYZER_CAPTURE__
#define __ANALYZER_CAPTURE__

#if defined(BUILD_PICO_2)
#include <RP2350.h>
#endif

typedef enum
{
    MODE_8_CHANNEL,
    MODE_16_CHANNEL,
    MODE_24_CHANNEL

} CHANNEL_MODE;

//Whether the last capture lost samples because its state machine stalled on a full FIFO (I3)
typedef enum
{
    OVERRUN_NONE,       //No stall: every sample was taken on time
    OVERRUN_DETECTED,   //The state machine stalled: samples are missing and the later ones are late
    OVERRUN_UNKNOWN     //Not measurable: a blast near one sample per clock always stalls at its end

} OVERRUN_STATE;

//What the capture engine knows about the last capture, for the status block (I10)
typedef struct
{
    OVERRUN_STATE overrun;          //Whether samples were lost (I3)
    uint32_t samplePeriod256;       //Sample period in 256ths of a system clock cycle, as the PIO's divider made it
    uint32_t triggerIndex;          //Index of the trigger sample in the samples GetBuffer returns
    uint32_t validPreSamples;       //Pre-trigger samples really captured; the triggerIndex - validPreSamples before them are fill
    uint32_t armedMicros;           //Time from the start of the capture to its end
    bool tailUnknown;               //GetBuffer could not place the samples, and returned none (F2)
    bool triggerNotFound;           //SetFindTrigger asked GetBuffer to find the trigger in the samples, and it could not (I21)
    int32_t triggerInputOffset;     //A history capture's: samples from the trigger sample to the first with the trigger input (GPIO1, the chain line) set; -1 otherwise (I20)

} CAPTURE_STATUS;

//Whether the next capture's GetBuffer is to place an Edge, Complex or Fast trigger where its condition began in
//the samples (I21, CAPTURE_FLAG_FIND_TRIGGER). Set before each capture is started
void SetFindTrigger(bool find);

//burstEdges: whether each burst after the first needs an edge of its own (CAPTURE_FLAG_BURST_EDGES, U1)
bool StartCaptureSimple(uint32_t freq, uint32_t preLength, uint32_t postLength, uint8_t loopCount, uint8_t measureBursts, bool burstEdges, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode);
bool StartCaptureBlast(uint32_t freq, uint32_t length, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode);
#ifdef SUPPORTS_COMPLEX_TRIGGER
bool StartCaptureComplex(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode);
bool StartCaptureFast(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode);

//The trigger of a history capture (I16)
typedef enum
{
    HISTORY_TRIGGER_EDGE,       //An edge of one channel: triggerPinBase, its value 1 for a falling edge. Or, with triggerPinBase
                                //MAX_CHANNELS, the trigger input itself rising: a chained board's (I20), which drives nothing
    HISTORY_TRIGGER_COMPLEX,    //A pattern of up to 16 channels, as StartCaptureComplex's
    HISTORY_TRIGGER_FAST        //A pattern of up to 5 channels, as StartCaptureFast's

} HISTORY_TRIGGER;

bool StartCaptureHistory(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, HISTORY_TRIGGER triggerKind, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode);
void CaptureKeepAlive();
#endif
bool StopCapture();
bool IsCapturing();
OVERRUN_STATE GetCaptureOverrun();
void GetCaptureStatus(CAPTURE_STATUS* status);
uint8_t* GetBuffer(uint32_t* bufferSize, uint32_t* firstSample, CHANNEL_MODE* captureMode);
volatile uint32_t* GetTimestamps(uint8_t* length);
//Each stamp's SysTick wraps above the 8 bits in its GetTimestamps entry (CAPTURE_FLAG_WIDE_STAMPS, F64)
volatile uint32_t* GetTimestampsHigh();
void check_fast_interrupt();

#endif