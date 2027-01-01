# Shelf

A Windows app that moves projects to an external SSD and back without ever losing a file, and backs them up to GitHub.

![Shelf with example projects](docs/shelf.png)

Built with C#, .NET 9 and WPF. No NuGet packages.

## What it does

- **Shows your projects**, biggest first, with what is and isn't on GitHub.
- **Moves a project to the SSD** and brings it back to exactly where it came from.
- **Backs up to GitHub** on a separate `backup/<branch>` branch. Your own branches, staging area and history stay as they are.
- **Shows what fills a drive**, with a treemap, the biggest files and the file types.

## How a move stays safe

1. Check the free space, and that no program is using the folder.
2. Copy to a temporary name on the other drive.
3. Read every copied file again and compare its SHA-256 with the original.
4. Rename the copy into place, and only then delete the original.

If anything fails, or you press Stop, the original stays complete. If the PC shuts down halfway, the next start repairs or finishes the move. A different version that is already on the SSD is never overwritten.

Backups skip files that look like secrets, such as `.env` and private keys, and files GitHub refuses. The app lists what it skipped, so "backed up" never hides a gap.

## Run it

Needs Windows, the [.NET 9 SDK](https://dotnet.microsoft.com/download), [WizTree](https://diskanalyzer.com/) for fast scanning and git. Backups also need the [GitHub CLI](https://cli.github.com/).

```
dotnet run --project src
```

## Tests

```
dotnet run --project tests
```

The tests move real folders in a temporary directory and push to a local git server. They cover interrupted moves, files that change while copying, read-only and hidden files, long paths, worktrees and Git LFS. They also run on every push, except the two that need WizTree.

## Layout

| Folder | What |
|---|---|
| `src/Core` | Moving, scanning, git and storage, without any UI |
| `src` | The WPF window |
| `tests` | The test program, which uses `src/Core` directly |
