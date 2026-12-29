![Magpie](logo.png)

# Torznab extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The Torznab extension connects Magpie to torrent [indexers](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/storage-and-services.md#service-roles) that offer a Torznab feed.
Use it with a running [Jackett](https://github.com/Jackett/Jackett) or [Prowlarr](https://prowlarr.com) server to search trackers that the [Cardigann extension](https://github.com/magpie-media-platform/magpie/blob/main/src/Magpie.Extensions.Cardigann/README.md) cannot load. Some trackers also offer their own Torznab feed.

## Adding an indexer

Set up the tracker in Jackett or Prowlarr first and test it there. Then, with [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > Indexers**, select **Add Indexer**, and select **Torznab**. Add one indexer for each tracker, then test and save. Use torrent trackers only. Prowlarr also offers feeds of Usenet indexers, and this extension cannot download from them.

| Setting  | Value                                                                                                                                                                                                                                            |
| -------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Feed URL | In Jackett, select **Copy Torznab Feed**, for example `http://jackett:9117/api/v2.0/indexers/example/results/torznab/`. In Prowlarr, use the **Torznab Url** from the information page of the indexer, for example `http://prowlarr:9696/1/api`. |
| API Key  | The API key from the Jackett dashboard, or from **Settings > General** in Prowlarr. Leave it empty if the feed needs no key.                                                                                                                     |

In containers, `localhost` is the Magpie container. Use a name that resolves on a shared container network. Magpie sends the API key only to the scheme, host, and port of the feed URL. If the server creates its download links with a different address, the failed grab names that address. Search again, and if the address stays the same, use it in the feed URL. If a reverse proxy ends the TLS connection, let it send the `X-Forwarded-Proto` header, so that the links use HTTPS.

## Verifying an indexer

The connection test runs a search, so it also shows whether Jackett or Prowlarr can sign in to the tracker. If it fails, test the tracker there first. Prowlarr disables a tracker for a while after a failure, and a successful test in Prowlarr enables it again.
Then run an interactive search for a known title and grab one release. When you search an indexer for a show by its IMDb or TMDb id, also enter a season. Without one, the search looks for movies.

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
