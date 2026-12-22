package org.libationmobile.app;

import android.media.MediaDataSource;

import androidx.media3.common.MediaItem;
import androidx.media3.common.Player;
import androidx.media3.datasource.MediaDataSourceAdapter;
import androidx.media3.datasource.DataSource;
import androidx.media3.exoplayer.source.MediaSource;
import androidx.media3.exoplayer.source.ProgressiveMediaSource;

/** Supplies Media3 with bytes from TDLib's growing local cache without a local HTTP server. */
public final class TelegramProgressivePlaybackBridge {
    private TelegramProgressivePlaybackBridge() { }

    public static void setMediaSource(Object playerObject, MediaItem item, MediaDataSource mediaDataSource) {
        Player player = (Player) playerObject;
        DataSource.Factory factory = () -> new MediaDataSourceAdapter(mediaDataSource, false);
        MediaSource source = new ProgressiveMediaSource.Factory(factory).createMediaSource(item);
        player.setMediaSource(source);
    }
}
