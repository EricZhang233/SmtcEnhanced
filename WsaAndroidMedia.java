// SPDX-License-Identifier: GPL-3.0-only

import android.app.Notification;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.Icon;
import android.media.MediaMetadata;
import android.media.session.MediaController;
import android.media.session.MediaSessionManager;
import android.media.session.PlaybackState;
import android.net.Uri;
import android.os.Looper;
import android.os.Handler;
import android.os.HandlerThread;
import java.util.List;
import android.os.SystemClock;
import android.service.notification.StatusBarNotification;
import android.util.Base64;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.lang.reflect.Method;
import java.util.Objects;
import org.json.JSONObject;

public final class WsaAndroidMedia {
    private static final String SHELL = "com.android.shell";
    private static final long SEEK = PlaybackState.ACTION_SEEK_TO;
    private static final long SPEED = 4194304L;
    private static final long REPEAT = 262144L;
    private static final long SHUFFLE = 2097152L;
    private static final String COMPAT = "android.support.v4.media.session.action.";
    private static final int[] ARTWORK_RETRY_DELAYS_MS = {300, 750, 1500};

    public static void main(String[] args) throws Exception {
        Looper.prepareMainLooper();
        Class<?> activityThread = Class.forName("android.app.ActivityThread");
        java.lang.reflect.Constructor<?> constructor = activityThread.getDeclaredConstructor();
        constructor.setAccessible(true);
        Object thread = constructor.newInstance();
        Context context = ((Context)activityThread.getMethod("getSystemContext").invoke(thread))
            .createPackageContext(SHELL, 0);
        Class<?> mediaServices = Class.forName("android.media.MediaServiceManager");
        Class<?> mediaInitializer = Class.forName("android.media.MediaFrameworkPlatformInitializer");
        mediaInitializer.getMethod("setMediaServiceManager", mediaServices)
            .invoke(null, mediaServices.getDeclaredConstructor().newInstance());
        MediaSessionManager manager = context.getSystemService(MediaSessionManager.class);
        if (args.length == 1 && args[0].equals("serve")) {
            serve(context, manager);
            return;
        }
        handle(context, manager, args);
    }

    private static void serve(Context context, MediaSessionManager manager) throws Exception {
        HandlerThread thread = new HandlerThread("WsaSmtc-session");
        thread.start();
        Handler handler = new Handler(thread.getLooper());
        final class Monitor {
            MediaController controller;
            final ArtworkCache cache = new ArtworkCache();
            List<MediaController> known = java.util.Collections.emptyList();
            final java.util.Map<android.media.session.MediaSession.Token, MediaController> watched =
                new java.util.HashMap<>();
            boolean artworkDirty;
            boolean publishScheduled;
            int artworkRetries;
            final Runnable retryArtwork = () -> schedule(true);
            final Runnable publish = new Runnable() {
                @Override public void run() {
                    publishScheduled = false;
                    try {
                        boolean includeArt = artworkDirty;
                        artworkDirty = false;
                        JSONObject data = controller == null ? new JSONObject() :
                            snapshot(context, controller, includeArt, cache);
                        write(data.toString());
                        if (includeArt && controller != null && (!data.has("packageName") || cache.image == null)
                            && artworkRetries < ARTWORK_RETRY_DELAYS_MS.length) {
                            handler.postDelayed(retryArtwork, ARTWORK_RETRY_DELAYS_MS[artworkRetries++]);
                        }
                    } catch (Exception error) {
                        report(error);
                    }
                }
            };
            final MediaController.Callback callback = new MediaController.Callback() {
                @Override public void onMetadataChanged(MediaMetadata metadata) { refreshArtwork(); }
                @Override public void onPlaybackStateChanged(PlaybackState state) { choose(); schedule(false); }
                @Override public void onSessionDestroyed() {
                    select(manager.getActiveSessions(null));
                }
            };
            void schedule(boolean includeArt) {
                artworkDirty |= includeArt;
                if (publishScheduled) return;
                publishScheduled = true;
                handler.postDelayed(publish, 80);
            }
            void refreshArtwork() {
                handler.removeCallbacks(retryArtwork);
                artworkRetries = 0;
                schedule(true);
            }
            void select(List<MediaController> sessions) {
                known = sessions;
                java.util.Set<android.media.session.MediaSession.Token> current = new java.util.HashSet<>();
                for (MediaController item : sessions) {
                    android.media.session.MediaSession.Token token = item.getSessionToken();
                    current.add(token);
                    if (!watched.containsKey(token)) {
                        item.registerCallback(callback, handler);
                        watched.put(token, item);
                    }
                }
                java.util.Iterator<java.util.Map.Entry<android.media.session.MediaSession.Token, MediaController>> entries =
                    watched.entrySet().iterator();
                while (entries.hasNext()) {
                    java.util.Map.Entry<android.media.session.MediaSession.Token, MediaController> item = entries.next();
                    if (!current.contains(item.getKey())) {
                        item.getValue().unregisterCallback(callback);
                        entries.remove();
                    }
                }
                choose();
            }
            void choose() {
                MediaController next = selectSession(known);
                if (controller == null && next == null) { schedule(false); return; }
                if (controller != null && next != null && controller.getSessionToken().equals(next.getSessionToken())) return;
                controller = next;
                cache.clear();
                refreshArtwork();
            }
        }
        Monitor monitor = new Monitor();
        MediaSessionManager.OnActiveSessionsChangedListener changes = monitor::select;
        try {
            manager.addOnActiveSessionsChangedListener(changes, null, handler);
            handler.post(() -> monitor.select(manager.getActiveSessions(null)));
            BufferedReader input = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
            String line;
            while ((line = input.readLine()) != null) {
                String[] arguments = line.trim().split(" +");
                handler.post(() -> {
                    try {
                        if (arguments[0].equals("read")) {
                            monitor.refreshArtwork();
                        } else if (monitor.controller != null
                            && monitor.controller.getPackageName().equals(arguments[1])
                            && Integer.toString(monitor.controller.getSessionToken().hashCode()).equals(arguments[2])
                            && send(monitor.controller, arguments)) {
                            write("ok");
                        } else {
                            report(new IllegalStateException("The selected Android session changed or declined the action."));
                        }
                    } catch (Exception error) { report(error); }
                });
            }
        } finally {
            manager.removeOnActiveSessionsChangedListener(changes);
            thread.quitSafely();
        }
    }

    private static synchronized void write(String line) {
        System.out.println(line);
        System.out.flush();
    }

    private static void report(Exception error) {
        JSONObject message = new JSONObject();
        try { message.put("error", error.toString()); }
        catch (Exception ignored) { return; }
        write(message.toString());
    }

    private static MediaController selectSession(List<MediaController> sessions) {
        MediaController selected = null;
        for (MediaController controller : sessions) {
            PlaybackState state = controller.getPlaybackState();
            if (state == null || !isAvailable(state.getState())) continue;
            if (selected == null) selected = controller;
            if (state.getState() == PlaybackState.STATE_PLAYING) return controller;
        }
        return selected;
    }

    private static boolean isAvailable(int state) {
        return state == PlaybackState.STATE_PLAYING || state == PlaybackState.STATE_PAUSED
            || state == PlaybackState.STATE_BUFFERING || state == PlaybackState.STATE_CONNECTING
            || state == PlaybackState.STATE_FAST_FORWARDING || state == PlaybackState.STATE_REWINDING;
    }

    private static void handle(Context context, MediaSessionManager manager, String[] args) throws Exception {
        if (args.length == 0 || args[0].equals("read")) {
            MediaController selected = null;
            for (MediaController controller : manager.getActiveSessions(null)) {
                PlaybackState state = controller.getPlaybackState();
                if (controller.getMetadata() == null || state == null) continue;
                int status = state.getState();
                if (status == PlaybackState.STATE_NONE || status == PlaybackState.STATE_ERROR) continue;
                if (selected == null) selected = controller;
                if (status == PlaybackState.STATE_PLAYING) { selected = controller; break; }
            }
            System.out.println(selected == null ? "{}" : snapshot(context, selected, true, new ArtworkCache()).toString());
            return;
        }
        for (MediaController controller : manager.getActiveSessions(null)) {
            if (controller.getPackageName().equals(args[1]) &&
                Integer.toString(controller.getSessionToken().hashCode()).equals(args[2])) {
                if (send(controller, args)) {
                    System.out.println("ok");
                    return;
                }
                break;
            }
        }
        throw new IllegalStateException("The selected session no longer supports that request.");
    }

    private static final class ArtworkCache {
        Bitmap image;
        boolean initialized;
        String appPackage;
        String appName;
        String appIcon;
        void clear() { image = null; initialized = false; }

        String applicationName(Context context, String packageName) {
            if (!packageName.equals(appPackage)) {
                appPackage = packageName;
                appName = packageName;
                appIcon = "";
                try {
                    android.content.pm.PackageManager manager = context.getPackageManager();
                    android.content.pm.ApplicationInfo info = manager.getApplicationInfo(packageName, 0);
                    CharSequence label = manager.getApplicationLabel(info);
                    if (label != null && label.length() != 0) appName = label.toString();
                    Drawable icon = manager.getApplicationIcon(info);
                    Bitmap bitmap = Bitmap.createBitmap(40, 40, Bitmap.Config.ARGB_8888);
                    try {
                        icon.setBounds(0, 0, 40, 40);
                        icon.draw(new Canvas(bitmap));
                        appIcon = encode(bitmap);
                    } finally { bitmap.recycle(); }
                } catch (android.content.pm.PackageManager.NameNotFoundException | RuntimeException ignored) {}
            }
            return appName;
        }

        void put(JSONObject destination, Bitmap next) throws Exception {
            boolean unchanged = initialized && (next == image || (next != null && image != null && next.sameAs(image)));
            if (!unchanged) destination.put("thumbnail", next == null ? "" : encode(next));
            image = next;
            initialized = true;
        }
    }

    private static JSONObject snapshot(Context context, MediaController controller, boolean includeArtwork, ArtworkCache cache) throws Exception {
        MediaMetadata metadata = controller.getMetadata();
        PlaybackState state = controller.getPlaybackState();
        if (metadata == null || state == null || !isAvailable(state.getState())) return new JSONObject();

        JSONObject result = new JSONObject();
        String packageName = controller.getPackageName();
        result.put("packageName", packageName);
        result.put("appName", cache.applicationName(context, packageName));
        result.put("appIcon", cache.appIcon);
        result.put("token", controller.getSessionToken().hashCode());
        result.put("status", state.getState());
        result.put("actions", state.getActions());
        result.put("rate", state.getPlaybackSpeed());
        result.put("duration", metadata.getLong(MediaMetadata.METADATA_KEY_DURATION));
        long position = state.getPosition();
        long updated = state.getLastPositionUpdateTime();
        if (position >= 0 && updated > 0 && state.getState() == PlaybackState.STATE_PLAYING) {
            position = Math.max(0L, position + Math.round(
                (SystemClock.elapsedRealtime() - updated) * (double)state.getPlaybackSpeed()));
        }
        result.put("position", position);
        result.put("title", text(metadata, MediaMetadata.METADATA_KEY_DISPLAY_TITLE, MediaMetadata.METADATA_KEY_TITLE));
        result.put("artist", text(metadata, MediaMetadata.METADATA_KEY_ARTIST));
        result.put("album", text(metadata, MediaMetadata.METADATA_KEY_ALBUM));
        result.put("albumArtist", text(metadata, MediaMetadata.METADATA_KEY_ALBUM_ARTIST));
        result.put("genre", text(metadata, MediaMetadata.METADATA_KEY_GENRE));
        result.put("track", metadata.getLong(MediaMetadata.METADATA_KEY_TRACK_NUMBER));
        result.put("trackCount", metadata.getLong(MediaMetadata.METADATA_KEY_NUM_TRACKS));
        Bitmap art = includeArtwork ? artwork(context, metadata) : null;
        Notification notification = (includeArtwork && art == null) || result.optString("title").isEmpty()
            || result.optString("artist").isEmpty() ? playerNotification(controller) : null;
        if (notification != null && notification.extras != null) {
            if (result.optString("title").isEmpty()) {
                result.put("title", Objects.toString(notification.extras.getCharSequence(Notification.EXTRA_TITLE), ""));
            }
            if (result.optString("artist").isEmpty()) {
                result.put("artist", Objects.toString(notification.extras.getCharSequence(Notification.EXTRA_TEXT), ""));
            }
            if (includeArtwork && art == null) art = notificationArtwork(context, notification);
        }
        if (includeArtwork) cache.put(result, art);
        return result;
    }

    private static String text(MediaMetadata metadata, String... keys) {
        for (String key : keys) {
            String value = metadata.getString(key);
            if (value != null && !value.isEmpty()) return value;
        }
        return "";
    }

    private static Bitmap artwork(Context context, MediaMetadata metadata) {
        for (String key : new String[] {MediaMetadata.METADATA_KEY_DISPLAY_ICON,
                MediaMetadata.METADATA_KEY_ART, MediaMetadata.METADATA_KEY_ALBUM_ART}) {
            Bitmap bitmap = metadata.getBitmap(key);
            if (bitmap != null) return bitmap;
        }
        for (String key : new String[] {MediaMetadata.METADATA_KEY_DISPLAY_ICON_URI,
                MediaMetadata.METADATA_KEY_ART_URI, MediaMetadata.METADATA_KEY_ALBUM_ART_URI}) {
            String value = metadata.getString(key);
            if (value == null) continue;
            Uri uri = Uri.parse(value);
            if (!"content".equals(uri.getScheme()) && !"android.resource".equals(uri.getScheme())) continue;
            try (InputStream stream = context.getContentResolver().openInputStream(uri)) {
                Bitmap bitmap = BitmapFactory.decodeStream(stream);
                if (bitmap != null) return bitmap;
            } catch (Exception ignored) { /* A private URI may not be accessible to shell. */ }
        }
        return null;
    }

    private static Notification playerNotification(MediaController controller) {
        try {
            Method getService = Class.forName("android.app.NotificationManager").getMethod("getService");
            Object service = getService.invoke(null);
            Method getActive = Class.forName("android.app.INotificationManager")
                .getMethod("getActiveNotifications", String.class);
            StatusBarNotification[] records = (StatusBarNotification[])getActive.invoke(service, SHELL);
            if (records == null) return null;
            for (StatusBarNotification record : records) {
                if (!record.getPackageName().equals(controller.getPackageName())) continue;
                Notification item = record.getNotification();
                if (item.extras != null && controller.getSessionToken().equals(
                    item.extras.getParcelable(Notification.EXTRA_MEDIA_SESSION))) return item;
            }
        } catch (ReflectiveOperationException | RuntimeException ignored) {
            // Notification visibility varies by Android build; session data remains available.
        }
        return null;
    }

    private static Bitmap notificationArtwork(Context context, Notification notification) {
        Icon icon = notification.getLargeIcon();
        if (icon == null) return null;
        try {
            Drawable drawable = icon.loadDrawable(context);
            if (drawable == null) return null;
            Bitmap image = Bitmap.createBitmap(192, 192, Bitmap.Config.ARGB_8888);
            drawable.setBounds(0, 0, 192, 192);
            drawable.draw(new Canvas(image));
            return image;
        } catch (RuntimeException ignored) { return null; }
    }

    private static String encode(Bitmap image) {
        double scale = Math.min(1, 384.0 / Math.max(image.getWidth(), image.getHeight()));
        Bitmap scaled = Bitmap.createScaledBitmap(image,
            Math.max(1, (int)(image.getWidth() * scale)), Math.max(1, (int)(image.getHeight() * scale)), true);
        ByteArrayOutputStream output = new ByteArrayOutputStream();
        scaled.compress(Bitmap.CompressFormat.PNG, 100, output);
        return Base64.encodeToString(output.toByteArray(), Base64.NO_WRAP);
    }

    private static boolean send(MediaController controller, String[] args) {
        PlaybackState state = controller.getPlaybackState();
        if (state == null) return false;
        long allowed = state.getActions();
        MediaController.TransportControls controls = controller.getTransportControls();
        switch (args[0]) {
            case "play":
                if ((allowed & (PlaybackState.ACTION_PLAY | PlaybackState.ACTION_PLAY_PAUSE)) == 0) return false;
                controls.play(); return true;
            case "pause":
                if ((allowed & (PlaybackState.ACTION_PAUSE | PlaybackState.ACTION_PLAY_PAUSE)) == 0) return false;
                controls.pause(); return true;
            case "stop":
                if ((allowed & PlaybackState.ACTION_STOP) == 0) return false;
                controls.stop(); return true;
            case "next":
                if ((allowed & PlaybackState.ACTION_SKIP_TO_NEXT) == 0) return false;
                controls.skipToNext(); return true;
            case "previous":
                if ((allowed & PlaybackState.ACTION_SKIP_TO_PREVIOUS) == 0) return false;
                controls.skipToPrevious(); return true;
            case "fastforward":
                if ((allowed & PlaybackState.ACTION_FAST_FORWARD) == 0) return false;
                controls.fastForward(); return true;
            case "rewind":
                if ((allowed & PlaybackState.ACTION_REWIND) == 0) return false;
                controls.rewind(); return true;
            case "seek":
                if ((allowed & SEEK) == 0) return false;
                MediaMetadata data = controller.getMetadata();
                long duration = data == null ? 0 : data.getLong(MediaMetadata.METADATA_KEY_DURATION);
                long position = Long.parseLong(args[3]);
                if (duration <= 0 || position < 0 || position > duration) return false;
                controls.seekTo(position); return true;
            case "speed":
                if ((allowed & SPEED) == 0) return false;
                float rate = Float.parseFloat(args[3]);
                if (!Float.isFinite(rate) || rate == 0) return false;
                controls.setPlaybackSpeed(rate); return true;
            case "repeat":
            case "shuffle":
                boolean repeat = args[0].equals("repeat");
                if ((allowed & (repeat ? REPEAT : SHUFFLE)) == 0) return false;
                String mode = repeat ? "REPEAT_MODE" : "SHUFFLE_MODE";
                android.os.Bundle bundle = new android.os.Bundle();
                bundle.putInt(COMPAT + "ARGUMENT_" + mode, Integer.parseInt(args[3]));
                controls.sendCustomAction(COMPAT + "SET_" + mode, bundle);
                return true;
            default: return false;
        }
    }
}
