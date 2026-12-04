# NFO Chapters

A plugin that reads chapters from a video's `.nfo` file and saves them in Jellyfin. Mainly useful for remote `.strm` files, where Jellyfin can't always read chapters from the video.

Works for episodes, movies, music videos and home videos (any library type that holds videos).

> This plugin works well with my fork of [ytdlp2STRM](https://github.com/sylphaenos/ytdlp2STRM),
> which pre-writes chapters (and chapter images) to NFO files.

## Use
The plugin is OFF until you turn it on for a library:

1. Dashboard > Libraries > your library > Manage Library.
1. Under "Metadata downloaders" for the video type (Episodes, Movies, Music Videos, Videos), check "NFO Chapters". Nothing is downloaded; this is just the plugin's on/off switch.
1. If using chapter images, make sure "Extract chapter images" is ON (or Jellyfin will delete them).
1. Save, then refresh metadata (or rescan).

"Mixed" libraries have no such list, so the plugin is always on for those.

## NFO file
The plugin reads `<video file name>.nfo` next to the video. For movies it also reads `movie.nfo` in the same folder.

`start` is in seconds. The text inside `<chapter>` is an optional image path (full path, or relative to the NFO folder). The root element doesn't matter (`<episodedetails>`, `<movie>`, `<musicvideo>`, etc.)

```xml
<episodedetails>
  <chapters>
    <chapter start="0" title="Just Chatting">/full/path/v9/000.jpg</chapter>
    <chapter start="2688" title="Gaming">v9/001.jpg</chapter>
    <chapter start="5000" title="No image"/>
  </chapters>
</episodedetails>
```

If the NFO has `<chapters>`, they replace the chapters Jellyfin already has for that video. If the NFO has no `<chapters>`, nothing changes.

### Runtime (.strm files)
Jellyfin drops all chapters if the video has no runtime, which can be the case with `.strm` files. If possible, the plugin takes it from the NFO: `<fileinfo><streamdetails><video><durationinseconds>`, or `<runtime>` (minutes).

### Chapter images
- Use JPEG files.
- The plugin makes a symlink to each image in Jellyfin's own chapter image folder (`<metadata>/chapters/`), so images aren't stored twice. Jellyfin's "Extract Chapter Images" task deletes chapter images anywhere else. If a symlink can't be made (e.g. Windows without permission), it copies.
- Images must be somewhere in one of these folders: the NFO's folder, one of the library's folders, or Jellyfin's data folder (`/config/data` in Docker).
- In Docker, the image path must be the path inside the container.
- Turn ON "Extract chapter images" for the library. When off, it deletes all chapter images, including these. When on, Jellyfin sees the image is already there and doesn't extract a new one. Chapters without an image in the NFO still get an extracted frame.

## Build from source
Requires the .NET 10 SDK, or Docker:

    docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish Jellyfin.Plugin.NfoChapters.csproj -c Release -o out

## AI Usage
I'm an experienced software developer who is new to C#. I used AI chatbot tools to help develop this plugin. All of it was carefully directed and reviewed by me, a human.
