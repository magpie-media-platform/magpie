![Magpie](logo.png)

# SABnzbd extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The SABnzbd extension integrates Magpie with SABnzbd 3.3 or later, so Magpie can use it as a [download client](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#service-roles).
Magpie sends Usenet [releases](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md) to a running SABnzbd instance and monitors transfer progress.
Magpie then [imports the completed files](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#following-completion) into the library.

## Adding a connection

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > Download Clients**, select SABnzbd, and set **Host** to the full WebUI address, including scheme and port (e.g. `http://localhost:8080`).
Supply your **API Key** from SABnzbd (**Config > General**), then test and save.

| Setting       | Default and effect                                         |
| ------------- | ---------------------------------------------------------- |
| Host          | Base URL of the SABnzbd WebUI.                             |
| API Key       | Required. Found under Config > General in SABnzbd.         |
| Category      | `magpie`. Set this category in SABnzbd to group downloads. |
| Add as paused | Off. When on, new downloads wait in a paused state.        |
| Priority      | `0` (Normal). Priority applied to added transfers.         |

In containers, `localhost` is the Magpie container. Use a host name that resolves on a shared container network, such as `http://sabnzbd:8080`. If SABnzbd blocks the connection, add the name to **host_whitelist** under **Config > Special**.

## Preparing the completed-file path

Magpie must read the files that SABnzbd reports. If SABnzbd reports `/downloads/complete` but Magpie sees them at `/media/downloads`, add a [remote path mapping](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#remote-paths). A mapping translates path prefixes and does not mount storage.
Do not end the folder of the category in SABnzbd with `*`. Magpie needs a separate folder for each job.

## Verifying a download

Grab one release and follow it on the **Active** tab of **Downloads**, selecting **Resume** if **Add as paused** is on.
When the transfer completes, follow it on the **History** tab through import and find the file in the title's **Files** view.

Do not set **History Retention** in SABnzbd to delete completed jobs. Magpie needs the history to find the finished files.
SABnzbd cannot delete completed files through its history API. **Remove** keeps the record when it cannot delete these files.
To let Magpie clear completed history entries, turn off **Delete files from client** for this client.
Use **Forget** to remove only the Magpie record. See [download actions](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md#controlling-or-removing-a-download).

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
