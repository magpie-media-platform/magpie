![Magpie](logo.png)

# Newznab extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The Newznab extension integrates Magpie with Newznab-compatible Usenet indexers.
Magpie searches for Usenet [releases](https://github.com/magpie-media-platform/magpie/blob/main/docs/using/search-and-download.md) through Newznab API endpoints and retrieves `.nzb` payload files for download clients.

## Adding a connection

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > Indexers** and select **Add Indexer**.
Select a preset, or **Newznab** for any other indexer, enter your API key, then test and save.
For a Usenet indexer in Prowlarr, select **Newznab** and use its address in Prowlarr as the base URL, for example `http://prowlarr:9696/1`.

| Setting  | Default and effect                                                                                |
| -------- | ------------------------------------------------------------------------------------------------- |
| Base URL | Preconfigured on presets. For generic Newznab, set this to the full indexer address.              |
| API Key  | Required. Credential for your account on the indexer.                                             |
| API Path | The relative API path. The default is `/api/v1/api` for Tabula Rasa and `/api` for other presets. |

### Included presets

The extension includes these presets.

- NZBGeek
- DrunkenSlug
- NinjaCentral
- NZBFinder
- Nzb.life
- AltHUB
- NZBPlanet
- SceneNZBs
- abNZB
- Tabula Rasa
- Miatrix
- DOGnzb

## Verifying an indexer

Test the connection in the indexer configuration. Magpie reads the capabilities with `t=caps` and checks the key with a search for one result. Magpie also repeats this test in the background, and each one can count toward the daily API limit of your account.
Perform a release search from a media title view to verify that the indexer returns results.

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
