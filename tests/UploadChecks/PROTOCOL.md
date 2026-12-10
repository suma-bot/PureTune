# Personal cloud music upload: contract and evidence

Inspected 2026-12-10 (Asia/Shanghai). This feature uploads a user-selected file to that user's existing NetEase account. The code was written independently from the request/response contract. No third-party implementation was copied, downloaded as an executable, or executed.

## Sources inspected

1. NeteaseCloudMusicApi Enhanced: [module/cloud.js](https://github.com/neteasecloudmusicapienhanced/api-enhanced/blob/main/module/cloud.js), [plugins/songUpload.js](https://github.com/neteasecloudmusicapienhanced/api-enhanced/blob/main/plugins/songUpload.js). These describe check, separate metadata/audio token allocations, LBS discovery, raw-byte upload, cloud info and publish. These `main` links are mutable; the inspected source has the two-token flow described below. The repository's [LICENSE](https://github.com/neteasecloudmusicapienhanced/api-enhanced/blob/main/LICENSE) is MIT, copyright Binaryify 2013–2022.
2. go-musicfox/netease-music: [service/cloud_service.go](https://github.com/go-musicfox/netease-music/blob/master/service/cloud_service.go), [util/nos.go](https://github.com/go-musicfox/netease-music/blob/master/util/nos.go). Independently confirms the two-token flow, `999000` bitrate sentinel, hex MD5, LBS service, info and publish. `master` links are mutable. Neither root `LICENSE` nor `LICENSE.txt` was available at the inspected URLs (404); no code from this project is included in this implementation, and no licence grant is inferred.
3. Pinned independent Go reference: [chaunsin/netease-cloud-music v0.8.1 api/weapi/cloud.go](https://github.com/chaunsin/netease-cloud-music/blob/v0.8.1/api/weapi/cloud.go). Confirms exact WEAPI hosts/paths, file extensions MP3/M4A/FLAC as examples, chunk `offset`/`complete`/`version`/`context`, whole-file hex MD5, response `offset`/`context`/`errCode`, and publish code 200/201. Its source header declares `SPDX-License-Identifier: MIT`, copyright chaunsin 2024–2026. The cloud agent independently inspected this source and confirmed the shared account/session helper contracts.
4. Pinned Node cross-reference supplied by the lead: [yanranxiaoxi/NeteaseCloudMusicApi cloud.js at 77a0dcda](https://github.com/yanranxiaoxi/NeteaseCloudMusicApi/blob/77a0dcda/module/cloud.js). The primary Enhanced and Go sources above, rather than an unverified claim of live upload, are the basis of the implementation.

These are public client implementations of an undocumented upstream API, not an official guarantee of current server behaviour. The offline checks verify the actual application flow and transmitted bytes. No real account was used to test it.

## Implemented request contract

All authenticated requests reuse `PostCloudAsync` -> the application's existing `PostWeApiAsync`, encryption, CSRF token and logged-in CookieContainer. The helper accepts only a Boolean choice between two fixed HTTPS hosts. The production handler disables redirects. Account ID is checked against `/weapi/nuser/account/get` before upload; the captured owner and session revision are checked before and after every control request and during streaming. Request initiation is inside the shared session lock. A changed account, cancellation, HTTP error, invalid JSON or rejected service code stops later steps.

| Stage | HTTPS host and path | Required fields/result |
| --- | --- | --- |
| Verify owner | `music.163.com/weapi/nuser/account/get` | `code=200`, `profile.userId` equals captured current user |
| Check | `interface.music.163.com/weapi/cloud/upload/check` | `bitrate="999000"`, `ext=""`, file length, whole-file hex `md5`, `songId="0"`, `version=1`; require code 200, Boolean `needUpload`, positive `songId` |
| Metadata allocation | `music.163.com/weapi/nos/token/alloc` | `bucket=""`, extension, title as filename, `local=false`, `nos_product=3`, `type="audio"`, `md5`; require code 200 and positive `result.resourceId` |
| Audio allocation (when needed) | same token endpoint | `bucket="jd-musicrep-privatecloud-audio-public"`; require token and objectKey; reject a conflicting returned bucket |
| Discover node (when needed) | `wanproxy.127.net/lbs?version=1.0&bucketname=jd-musicrep-privatecloud-audio-public` | Only the independently evidenced exact `nosup-hz1.127.net` host is accepted; HTTP announcements are upgraded to HTTPS. Other hosts, IPs, ports, credentials and non-root URLs fail closed |
| Transfer (when needed) | `https://nosup-hz1.127.net/{fixed-bucket}/{escaped-object-key}` | POST raw file bytes in 8 MiB bounded streams, query `offset`, `complete`, `version=1.0`, prior returned `context`; `x-nos-token`, per-chunk Content-Length, audio MIME and whole-file lowercase hexadecimal Content-MD5. Require successful HTTP, no NOS `errCode`, exact confirmed cumulative `offset`, and non-empty intermediate `context` |
| Cloud info | `music.163.com/weapi/upload/cloud/info/v2` | `md5`, check `songid`, original `filename`, filename stem as `song`, unknown album/artist, `bitrate="999000"`, metadata allocation `resourceId`; require code 200 and positive new `songId` |
| Publish | `interface.music.163.com/weapi/cloud/pub/v2` | info `songid`; accept code 200, or code 201 only with the same positive `privateCloud.songId`; only then report progress 100 |

`needUpload=false` explicitly skips audio allocation, LBS and all file bytes. A missing, null, numeric or otherwise ambiguous `needUpload` is a failure. Neither successful token allocation nor HTTP 2xx alone is treated as successful publication.

NOS uses a separate HttpClient with `UseCookies=false`, `UseDefaultCredentials=false`, `AllowAutoRedirect=false`. It has no music Origin/Referer/Authorization/Cookie headers. The LBS call carries no upload token. Only upload requests carry the NOS token. A 3xx response is an error; the service-provided `outerUrl` is never used as a destination. File reads are bounded to 128 KiB and protocol responses to 64 KiB; the entire file is not buffered in production.

## Form integration and limits

Public method:

```csharp
Task UploadCloudTrackAsync(string path, IProgress<int>? progress = null, CancellationToken ct = default)
```

* File-picker filter: `音频文件 (*.mp3;*.flac;*.m4a)|*.mp3;*.flac;*.m4a` (case-insensitive). MP3 is `audio/mpeg`, FLAC `audio/flac`, M4A `audio/mp4`. Other suffixes and empty files are rejected before any network call. These are the formats this client supports, not an exhaustive upstream format claim. The server still validates the selected audio.
* `NeteaseApiClient.CloudUploadMaxBytes = 1_073_741_824` is a **client resource limit (1 GiB)**. No reliable universal upstream single-file maximum was established. Server storage quota, per-account limits, content restrictions and current service errors remain authoritative; the client does not bypass them. The pinned Go source only tentatively associates check code 501 with file size and notes transient info 404 failures above 200 MB; those observations do not justify claiming an exact server limit.
* The caller may use WPF `Progress<int>`. Local open/read/hash and HTTP work run inside `Task.Run` and use asynchronous streams. The same read-only shared handle remains open from hashing through final publish, preventing concurrent writes and replacement on Windows.
* 0–99 means work is pending; 100 means the server accepted publication. `NeteaseCloudException` contains upstream code/login status where available; IO and network failures throw, and cancellation/account change throws `OperationCanceledException`. Refresh the user's cloud list after successful completion.
* Initial metadata uses the file stem and unknown album/artist, as permitted by the verified clients. `999000` is their upload protocol sentinel, not a measured bitrate or an advertised audio-quality conversion. No transcoding occurs.
* Cancellation stops subsequent transmission and publication. Bytes already accepted by NOS and any request already processed by the service cannot be undone. No automatic publish retry is attempted.
* The fixed allowlist intentionally rejects newly introduced upload node names until their provenance is reviewed. This can cause an explicit upload-node error rather than silently sending the file to an unreviewed host.

## Offline verification

Run `dotnet run --project tests/UploadChecks/UploadChecks.csproj -c Release`. The development machine currently has only .NET 11; the .NET 10 target is run with process-local `DOTNET_ROLL_FORWARD=Major` to use the installed runtime. No package, runtime or external program is downloaded for this test.

The executable links the real application client, shared cloud helpers, crypto and upload source. Fake HttpMessageHandlers replace only the network endpoints. Synthetic files and an offline numeric account are created under the test output directory and removed after the run. The test never opens network sockets or reads the real account's session file.

Coverage: byte-exact two-chunk upload, whole-file hash, MIME, Content-Length, exact trusted host/path, encryption form, no NOS account headers, context/offset/complete, Windows file write denial, explicit deduplication, malformed/expired/failed checks, token errors, hostile destinations, HTTPS upgrade, NOS redirects, HTTP/protocol failures, numeric/string NOS error codes, timeout distinguished from user cancellation, missing intermediate context, rejected cloud info, failed or ambiguous publication, cancellation during streaming and before info, logout during streaming, server/account mismatch, suffix/empty/oversize/missing-file validation, and worker-thread dispatch. The fake services verify actual request contents and call order, not a duplicate implementation of the upload algorithm.

Final observed result: **36 checks passed**, Release build, exit code 0, using the installed .NET 11 runtime with the process-local roll-forward described above. No real network or account was used.
