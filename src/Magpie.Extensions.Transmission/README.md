![Magpie](logo.png)

# Transmission extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The Transmission extension integrates Magpie with Transmission, so Magpie can use it as a [download client](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#service-roles).
Magpie sends torrent [releases](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md) to a running Transmission daemon and follows their progress.
Magpie then [imports the completed files](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#following-completion) into the library.

## Adding a connection

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > Download Clients**, select Transmission, and set **Host** to the Transmission RPC address (for example, `http://localhost:9091` or `http://localhost:9091/transmission/rpc`).
Add the **Username** and **Password** if Transmission requires authentication, then test and save.

| Setting                  | Default and effect                                                                                                         |
| ------------------------ | -------------------------------------------------------------------------------------------------------------------------- |
| Download directory       | Optional. When omitted, Transmission uses its default download directory.                                                  |
| Add as paused            | Off. When on, each new torrent waits for a manual **Resume**.                                                              |
| Honor client hold policy | On. Cleanup waits for Transmission to stop seeding. A ratio limit, an idle limit or a manual stop can release the torrent. |

In containers, `localhost` is the Magpie container. Use a name that resolves on a shared container network, such as `http://transmission:9091`. If Transmission rejects the name or the address of Magpie, add them to its `rpc-host-whitelist` and `rpc-whitelist` settings.

## Preparing the completed-file path

Magpie must read the files Transmission reports. If Transmission reports `/downloads` but Magpie sees them at `/media/downloads`, add a [remote path mapping](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#remote-paths). A mapping does not mount storage or grant access.

## Verifying a download

Grab one release and follow it on the **Active** tab of **Downloads**, selecting **Resume** if **Add as paused** is on.
Magpie supports **Pause** and **Resume**. Use the client itself to override its queue.
When the transfer completes, follow it on the **History** tab through import and find the file in the title's **Files** view.

Torrent imports copy the files and leave the source for Transmission, so both copies need space. If the client finishes but import fails, check the reported path, the mapping, and permissions.
For **Forget** versus **Remove**, see [download actions](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#controlling-or-removing-a-download).

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
