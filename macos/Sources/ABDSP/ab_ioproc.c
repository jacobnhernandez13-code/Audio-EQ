// The only Core Audio-specific part of the real-time code: turns the aggregate device's
// buffer lists into plain arrays for ab_mixer_process.

#ifdef __APPLE__

#include "ab_internal.h"

OSStatus ab_ioproc(AudioObjectID device,
                   const AudioTimeStamp *now,
                   const AudioBufferList *input_data,
                   const AudioTimeStamp *input_time,
                   AudioBufferList *output_data,
                   const AudioTimeStamp *output_time,
                   void *client_data)
{
    (void)device; (void)now; (void)input_time; (void)output_time;

    ab_mixer *mixer = (ab_mixer *)client_data;
    if (mixer == NULL || output_data == NULL) return noErr;

    const float *inputs[AB_MAX_STREAMS];
    uint32_t input_channels[AB_MAX_STREAMS];
    uint32_t input_count = 0;

    // The aggregate device presents the output device's own inputs first (a headset's
    // microphone, say), then one stream per tap, in tap-list order. The engine builds the
    // input map in the same order, with -1 for the device's own inputs.
    if (input_data != NULL) {
        input_count = input_data->mNumberBuffers;
        if (input_count > AB_MAX_STREAMS) input_count = AB_MAX_STREAMS;

        for (uint32_t i = 0; i < input_count; i++) {
            inputs[i] = (const float *)input_data->mBuffers[i].mData;
            input_channels[i] = input_data->mBuffers[i].mNumberChannels;
        }
    }

    float *outputs[AB_MAX_STREAMS];
    uint32_t output_channels[AB_MAX_STREAMS];
    uint32_t output_count = output_data->mNumberBuffers;
    if (output_count > AB_MAX_STREAMS) output_count = AB_MAX_STREAMS;

    uint32_t frames = 0;
    for (uint32_t i = 0; i < output_count; i++) {
        AudioBuffer *buffer = &output_data->mBuffers[i];
        outputs[i] = (float *)buffer->mData;
        output_channels[i] = buffer->mNumberChannels;

        if (frames == 0 && buffer->mNumberChannels > 0)
            frames = buffer->mDataByteSize / (uint32_t)(sizeof(float) * buffer->mNumberChannels);
    }

    // The input side must hold at least as many frames as we will read from it.
    for (uint32_t i = 0; i < input_count; i++) {
        const AudioBuffer *buffer = &input_data->mBuffers[i];
        if (buffer->mNumberChannels == 0 || buffer->mData == NULL) { inputs[i] = NULL; continue; }

        uint32_t available = buffer->mDataByteSize / (uint32_t)(sizeof(float) * buffer->mNumberChannels);
        if (available < frames) inputs[i] = NULL;
    }

    if (frames == 0) return noErr;

    ab_mixer_process(mixer, inputs, input_channels, input_count,
                     outputs, output_channels, output_count, frames);
    return noErr;
}

AudioDeviceIOProc ab_ioproc_pointer(void)
{
    return ab_ioproc;
}

#endif
