# First use

This is a Windows x64 development candidate. Extract the complete distribution ZIP and start `GameLibrary.Windows.exe`; building, an SDK and old app JSON files are unnecessary to launch it. Startup on a separate Windows machine without an SDK and full mandatory acceptance remain outstanding. The current verification application is v37c; identify its exact binaries by the manifest SHA256 values. The candidate folder is recorded in `artifacts/distribution-latest.txt` in the source workspace.

1. Open the app. The default managed area is `%LOCALAPPDATA%\GameLibraryNext`. It starts with an empty library. Keep this area, its extraction folder and new download folder separate from the old app and existing game installations.
2. Open settings and select the expanded folder and new download archive folder. The package includes 7-Zip 26.03, detected at first launch. Run `Install-VideoTools.ps1` from the extracted app folder in Windows PowerShell to download and verify the pinned FFmpeg/ffprobe 9.0.2 package from its producer, then restart the app. The script does not change execution policy or overwrite different existing tools. For manual setup, extract the [producer ZIP](https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.0.2-essentials_build.zip) and choose `bin/ffprobe.exe` and `bin/ffmpeg.exe` in settings. The expected ZIP SHA256 is `60F467265B1E312373DBCD92200C2618A74850F98D3D078E94296BB3FA2047BA`. Keep the producer LICENSE and README. FFmpeg binaries are downloaded separately and are not in the distribution ZIP.
3. Leave the external player blank to use the Windows default video app, or choose a player executable. Set game launch volume between 0 and 100%.
4. Choose English as the display language and save settings. Close normally and restart. Work titles, tags and source text retain their original contents.
5. Open Import and jobs, choose a ZIP/RAR/7z and register it. A video-only archive creates one collection with fixed child video IDs, even before extraction. Enter an archive password when needed; passwords are not stored.
6. Select the collection and one video. Check the tag target, enter a tag name and save it. Reimporting the same archive retains collection and video IDs and tags. Play the selected video to extract, verify and open it externally.

Folder registration shows a preview first. Confirm it with “Register this preview”. A changed folder requires another preview. A single video becomes a collection with one child. The Individual videos screen searches across collections; Library shows their parent works.

Register a local game folder or archive, confirm its type and release, and select the executable inside the verified installation. Windows, Android, trials, patches and DLC remain distinct release attributes. Names and version labels alone never prove identical contents or save compatibility.

Tag filters use selected chips, AND/OR and exclusions. A comma can be part of one tag name. Parent tags are inherited; excluding a tag on one video affects that video only. Renaming and merging dictionary tags retains original IDs. Review identity candidates and enter evidence before confirming or undoing work relationships.

Configure save targets as paths relative to an installation. Close the game before backing up or restoring saves. Restoring to another release requires explicit compatibility confirmation. Current saves are backed up before restoration. Storage candidates show recorded sizes; inspect current contents and saves before managing a selected installation. Verified updates retain older releases, installations and save generations.

Downloads retain pipeline stages, partial files, selected links, reservations and logs. Stop an operation and explicitly retry it from its history. Complete live source and mirror validation is still outstanding. Known application diagnostics are translated for display; original source text and external tool stderr retain their contents.

Registering a file downloaded from an article automatically applies its cached title, description, tags and article/store links. Manual fields and tag overrides take priority. Ambiguous article associations are recorded for review. Images can be acquired or refreshed from the work's information section.

Mirrors include alternate hosts such as Workupload and MediaFire. PC and Windows candidates take priority when present, followed by Japanese candidates within that platform. Different hosts for the same language, platform and edition are tried in order; manually selected links stay fixed. Multiple PC editions and file parts require a selection. Saved pipeline logs include each host's result.

Workupload checks and downloads run automatically in the background without clicking the host's Download button. The same browser session receives the archive; the app verifies its size and SHA-256 and continues the original item, including any registration/extraction reservation. Completed downloads are reverified and reused. If no download starts within 90 seconds, the item records a review reason. Stop or retry from the normal download screen. To resume one item, select its article and choose "Check and resume this item's alternate host".

An app backup includes a consistent DB, reference inventory, save generations and caches. It does not include all original games, videos or archives. Back up those originals separately. Restore a verified backup to a separate empty managed folder, then launch with:

```text
"C:\path\GameLibrary.Windows.exe" --data-root "D:\GameLibraryNext\recovered"
```

Reconfigure tool paths after restoration, inspect original file locations and explicitly re-extract required works. Fixed IDs, tags and manual relationships remain in the restored DB. See [the detailed recovery guide](recovery-ja.md).

Use normal close. The app waits for cancellation and recovery records; after 30 seconds it explains if stopping is still incomplete. Automatic organization and deletion of old releases are disabled.
