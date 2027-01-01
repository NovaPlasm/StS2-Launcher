package com.godot.game;

import android.content.Context;
import android.util.Log;

import java.io.File;
import java.io.IOException;

/**
 * Valve's client writes its own state under HOME, which is filesDir. It may cache the login there, so
 * it must not reach a shared backup or outlive a sign-out. The launcher's encrypted copy is the one in use.
 */
public final class SteamClientFiles {
	private static final String[] ROOTS = {"Steam", ".steam", ".local/share/Steam"};

	private SteamClientFiles() {}

	/** Path relative to the data directory or to filesDir. Case matters: the game's own saves use "steam". */
	static boolean contains(String relativePath) {
		if (relativePath == null) return false;
		String path = relativePath.replace('\\', '/');
		if (path.startsWith("files/")) path = path.substring("files/".length());
		for (String root : ROOTS) {
			if (path.equals(root) || path.startsWith(root + "/")) return true;
		}
		return false;
	}

	public static void delete(Context context) {
		for (String root : ROOTS) {
			try {
				ExtraSettingsRepository.deleteTreeNoFollow(new File(context.getFilesDir(), root));
			} catch (IOException error) {
				Log.w("Sts2Steam", "Unable to remove Steam client files: " + error.getClass().getSimpleName());
			}
		}
	}
}
