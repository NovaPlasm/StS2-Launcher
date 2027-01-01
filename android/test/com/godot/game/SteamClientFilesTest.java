package com.godot.game;

import android.app.Application;
import android.content.Context;
import android.net.Uri;

import com.godot.game.steam.auth.SteamAuthPreferencesShadow;
import com.godot.game.steam.auth.SteamAuthStore;

import org.junit.Test;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;
import org.robolectric.annotation.Config;

import java.io.File;
import java.nio.file.Files;
import java.util.zip.ZipFile;

import static org.junit.Assert.*;

@RunWith(RobolectricTestRunner.class)
@Config(sdk = 35, application = Application.class, shadows = {AndroidLinuxTestShadow.class, SteamAuthPreferencesShadow.class})
public class SteamClientFilesTest {
	private static final String[] CLIENT = {"Steam/config/config.vdf", ".steam/registry.vdf", ".local/share/Steam/config/loginusers.vdf"};
	private static final String SAVE = ".local/share/SlayTheSpire2/steam/42/profile.save";
	private final Context context = RuntimeEnvironment.getApplication();

	private File write(String path) throws Exception {
		File file = new File(context.getFilesDir(), path);
		Files.createDirectories(file.getParentFile().toPath());
		Files.write(file.toPath(), new byte[] {1});
		return file;
	}

	@Test public void fullBackupKeepsSavesAndOmitsTheSteamClient() throws Exception {
		for (String path : CLIENT) write(path);
		write(SAVE);
		write("Steamed.txt");
		File zip = new File(context.getCacheDir(), "backup.zip");
		new ExtraSettingsRepository(context).exportFullDataBackupZip(Uri.fromFile(zip));
		try (ZipFile out = new ZipFile(zip)) {
			for (String path : CLIENT) assertNull(path, out.getEntry("data/files/" + path));
			assertNotNull(out.getEntry("data/files/" + SAVE));
			assertNotNull(out.getEntry("data/files/Steamed.txt"));
		}
	}

	@Test public void signingOutRemovesOnlyTheSteamClient() throws Exception {
		File save = write(SAVE);
		for (String path : CLIENT) write(path);
		SteamAuthStore.clear(context);
		for (String path : CLIENT) assertFalse(path, new File(context.getFilesDir(), path).exists());
		assertTrue(save.isFile());
	}
}
