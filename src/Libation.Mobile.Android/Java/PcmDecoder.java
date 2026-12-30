package org.libationmobile.app;

import android.content.Context;
import android.media.MediaCodec;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import android.net.Uri;
import java.io.IOException;
import java.nio.ByteOrder;
import java.nio.ShortBuffer;

/** Decodes [startUs, endUs) of an audio file into blocks of 16-bit samples, mono or stereo. */
public final class PcmDecoder {
    private final MediaExtractor extractor = new MediaExtractor();
    private final MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
    private final boolean mono;
    private final long startUs, endUs;
    private MediaCodec decoder;
    private int rate, sourceChannels;
    private boolean inputDone, outputDone;
    private int held = -1;          // output buffer not yet fully copied
    private ShortBuffer samples;    // its remaining samples
    private long positionUs;

    public PcmDecoder(Context context, String source, boolean isUri, long startUs, long endUs, boolean mono) throws IOException {
        this.startUs = startUs;
        this.endUs = endUs;
        this.mono = mono;
        try {
            if (isUri) extractor.setDataSource(context, Uri.parse(source), null);
            else extractor.setDataSource(source);
            MediaFormat format = null;
            for (int i = 0; i < extractor.getTrackCount(); i++) {
                MediaFormat f = extractor.getTrackFormat(i);
                String mime = f.getString(MediaFormat.KEY_MIME);
                if (mime != null && mime.startsWith("audio/")) { format = f; extractor.selectTrack(i); break; }
            }
            if (format == null) throw new IOException("No audio track was found in this file.");
            if (startUs > 0) extractor.seekTo(startUs, MediaExtractor.SEEK_TO_PREVIOUS_SYNC);
            rate = format.getInteger(MediaFormat.KEY_SAMPLE_RATE);
            sourceChannels = format.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
            decoder = MediaCodec.createDecoderByType(format.getString(MediaFormat.KEY_MIME));
            format.setInteger("priority", 1); // background work: run as fast as the codec can
            decoder.configure(format, null, null, 0);
            decoder.start();
        } catch (IOException | RuntimeException e) {
            close();
            throw e;
        }
    }

    public int sampleRate() { return rate; }
    public int channels() { return mono ? 1 : Math.min(sourceChannels, 2); }
    public long positionUs() { return positionUs; }

    /** Returns the number of samples written into the block, or -1 when finished. */
    public int read(short[] block) {
        int written = 0;
        int idle = 0;
        while (true) {
            if (held >= 0) {
                written = copy(block, written);
                if (samples.remaining() >= sourceChannels) return written; // block full
                decoder.releaseOutputBuffer(held, false);
                held = -1;
            }
            if (outputDone) return written > 0 ? written : -1;
            while (!inputDone) {
                int in = decoder.dequeueInputBuffer(0);
                if (in < 0) break;
                int size = extractor.readSampleData(decoder.getInputBuffer(in), 0);
                long time = extractor.getSampleTime();
                if (size < 0 || time >= endUs) {
                    decoder.queueInputBuffer(in, 0, 0, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
                    inputDone = true;
                } else {
                    decoder.queueInputBuffer(in, 0, size, time, 0);
                    extractor.advance();
                }
            }
            int out = decoder.dequeueOutputBuffer(info, 5000);
            if (out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                MediaFormat f = decoder.getOutputFormat();
                rate = f.getInteger(MediaFormat.KEY_SAMPLE_RATE);
                sourceChannels = f.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
            } else if (out >= 0) {
                idle = 0;
                take(out);
            } else if (++idle > 2000) {
                throw new IllegalStateException("The audio decoder stopped responding.");
            }
        }
    }

    /** Trims one decoded buffer to the wanted range and holds it for copying. */
    private void take(int out) {
        if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) outputDone = true;
        long frames = info.size / (2L * Math.max(1, sourceChannels));
        long from = info.presentationTimeUs;
        long to = from + frames * 1000000L / rate;
        if (from >= endUs) outputDone = true;
        long skip = from < startUs ? (startUs - from) * rate / 1000000L : 0;
        long keep = to > endUs ? frames - (to - endUs) * rate / 1000000L : frames;
        if (to >= endUs) outputDone = true;
        if (frames <= 0 || to <= startUs || from >= endUs || keep <= skip) {
            decoder.releaseOutputBuffer(out, false);
            return;
        }
        positionUs = from;
        java.nio.ByteBuffer buffer = decoder.getOutputBuffer(out);
        buffer.position(info.offset + (int) skip * sourceChannels * 2);
        buffer.limit(info.offset + (int) Math.min(keep, frames) * sourceChannels * 2);
        samples = buffer.slice().order(ByteOrder.nativeOrder()).asShortBuffer();
        held = out;
    }

    private int copy(short[] block, int written) {
        int out = channels();
        int frames = Math.min(samples.remaining() / sourceChannels, (block.length - written) / out);
        if (sourceChannels == out) {
            samples.get(block, written, frames * out);
            return written + frames * out;
        }
        for (int i = 0; i < frames; i++) {
            int sum = 0, left = 0, right = 0;
            for (int c = 0; c < sourceChannels; c++) {
                short v = samples.get();
                sum += v;
                if (c == 0) left = v;
                if (c == 1) right = v;
            }
            if (out == 1) block[written++] = (short) (sum / sourceChannels);
            else { block[written++] = (short) left; block[written++] = (short) right; }
        }
        return written;
    }

    public void close() {
        if (decoder != null) {
            try { decoder.stop(); } catch (RuntimeException ignored) { }
            decoder.release();
            decoder = null;
        }
        extractor.release();
    }
}
