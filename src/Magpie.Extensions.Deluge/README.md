![Magpie](logo.png)

# Deluge extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The Deluge extension integrates Magpie with Deluge, so Magpie can use it as a [download client](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#service-roles).
Magpie sends torrent [releases](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md) to a running Deluge daemon via the Deluge Web UI and follows their progress.
Magpie then [imports the completed files](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#following-completion) into the library.

## Adding a connection

The extension needs Deluge 2. Configure the Deluge Web UI with exactly one daemon. All Web UI sessions share the selected daemon, so Magpie rejects a list with more than one daemon even if one is connected. If the Web UI is disconnected, Magpie connects to the listed daemon.

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > Download Clients**, select Deluge, and set **Host** to the Deluge Web UI address (for example, `http://localhost:8112`).
Add the **Password** for the Web UI, then test and save.
To apply labels, enable the **Label** plugin in Deluge. Downloads can continue without the plugin.

| Setting | Default and effect |
| --- | --- |
| Password | Required. The password for the Deluge Web UI. |
| Download directory | Optional. When omitted, Deluge uses its default download directory. |
| Label | `magpie`. Use letters, numbers, hyphens and underscores. Magpie converts the label to lowercase. |
| Add as paused | Off. When on, each new torrent waits for a manual **Resume**. |
| Honor client hold policy | On. Cleanup waits while Deluge seeds or queues a completed torrent. A stop ratio or a manual pause can release it. |

In containers, `localhost` is the Magpie container. Use a name that resolves on a shared container network, such as `http://deluge:8112`.

## Preparing the completed-file path

Magpie must read the files Deluge reports. If Deluge reports `/downloads` but Magpie sees them at `/media/downloads`, add a [remote path mapping](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#remote-paths). A mapping does not mount storage or grant access.

## Verifying a download

Grab one release and follow it on the **Active** tab of **Downloads**, selecting **Resume** if **Add as paused** is on.
Magpie supports **Pause** and **Resume**. Use the client itself to override its queue.
When the transfer completes, follow it on the **History** tab through import and find the file in the title's **Files** view.

Torrent imports copy the files and leave the source for Deluge, so both copies need space. If the client finishes but import fails, check the reported path, the mapping, and permissions.
For **Forget** versus **Remove**, see [download actions](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#controlling-or-removing-a-download).

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
