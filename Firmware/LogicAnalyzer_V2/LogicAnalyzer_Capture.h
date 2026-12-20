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

} CAPTURE_STATUS;

bool StartCaptureSimple(uint32_t freq, uint32_t preLength, uint32_t postLength, uint8_t loopCount, uint8_t measureBursts, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode);
bool StartCaptureBlast(uint32_t freq, uint32_t length, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPin, bool invertTrigger, CHANNEL_MODE captureMode);
#ifdef SUPPORTS_COMPLEX_TRIGGER
bool StartCaptureComplex(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode);
bool StartCaptureFast(uint32_t freq, uint32_t preLength, uint32_t postLength, const uint8_t* capturePins, uint8_t capturePinCount, uint8_t triggerPinBase, uint8_t triggerPinCount, uint16_t triggerValue, CHANNEL_MODE captureMode);
#endif
bool StopCapture();
bool IsCapturing();
OVERRUN_STATE GetCaptureOverrun();
void GetCaptureStatus(CAPTURE_STATUS* status);
uint8_t* GetBuffer(uint32_t* bufferSize, uint32_t* firstSample, CHANNEL_MODE* captureMode);
volatile uint32_t* GetTimestamps(uint8_t* length);
void check_fast_interrupt();

#endif