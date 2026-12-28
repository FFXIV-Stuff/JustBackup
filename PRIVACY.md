# JustBackup Privacy Policy

Last updated: December 16, 2026

JustBackup is a Dalamud plugin that creates user-requested backups of FINAL FANTASY XIV, Dalamud, XIVLauncher, and selected user folders.

## Information JustBackup accesses

JustBackup reads only the files and folders selected in its settings, including game configuration, plugin configuration, Dalamud configuration, XIVLauncher configuration, screenshots, logs, mods, MakePlace files, and ReShade files. It does not intentionally collect or transmit unrelated files.

The plugin excludes authentication credentials, passwords, tokens, OTP secrets, and similar sensitive launcher values from exported launcher configuration where possible.

## Local storage

Backups and JustBackup settings are stored locally on the user’s computer. The user controls the backup location, temporary location, retention rules, and exclusions.

Google OAuth refresh tokens are stored locally by the Google authentication library. JustBackup does not receive or store the user’s Google password. A bundled background program, `justbackup-worker.exe`, reads this token to upload backups and may finish a running backup after the game closes.

## Google Drive uploads

Google Drive upload is optional. When enabled, JustBackup uploads the completed backup archive to the Google Drive folder selected by the user. Files are uploaded to the user’s own Google account and are not sent to the JustBackup developer or any developer-controlled server.

The Google Drive permission requested is `drive.file`, which is limited to files created or used by JustBackup. Users can revoke access at any time from their Google Account security settings.

## Sharing and sale of information

JustBackup does not sell, rent, or share user files or personal information. JustBackup does not operate an analytics, advertising, or user-tracking service.

## Data deletion

Users can delete local backups, Google Drive backups, and the locally stored OAuth token at any time. Revoking Google Drive access prevents future uploads and downloads.

## Changes and contact

This policy may be updated when JustBackup’s functionality changes. Questions or privacy requests can be submitted through the project’s GitHub repository:

https://github.com/FFXIV-Stuff/JustBackup/issues
