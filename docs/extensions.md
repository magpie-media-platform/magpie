# First-party extensions

[Documentation](README.md)

Most of what Magpie does comes from [extensions](administration/extensions.md). Each first-party extension has a README covering what it adds and how to set it up. To add one, see [Installing an extension](administration/install-extensions.md).

## Content types

A content type defines how a kind of media is organized and which files it accepts. See [Movies](../src/Magpie.Extensions.Movies/README.md), [TV](../src/Magpie.Extensions.Tv/README.md), [Music](../src/Magpie.Extensions.Music/README.md), and [Books](../src/Magpie.Extensions.Books/README.md).

## Metadata

[Metadata providers](administration/metadata.md) supply titles, descriptions, and images, and power [Add content](using/collection.md#adding-a-title) and wishlists. See [TMDb](../src/Magpie.Extensions.Tmdb/README.md), [TVmaze](../src/Magpie.Extensions.Tvmaze/README.md), [MusicBrainz](../src/Magpie.Extensions.MusicBrainz/README.md), [Open Library](../src/Magpie.Extensions.OpenLibrary/README.md), and [Wikidata](../src/Magpie.Extensions.Wikidata/README.md).

## Connecting services and inspecting files

These connect Magpie to [services](administration/storage-and-services.md#service-roles). See [Cardigann](../src/Magpie.Extensions.Cardigann/README.md), [Newznab](../src/Magpie.Extensions.Newznab/README.md), and [Torznab](../src/Magpie.Extensions.Torznab/README.md) for indexers, [qBittorrent](../src/Magpie.Extensions.Qbittorrent/README.md), [Transmission](../src/Magpie.Extensions.Transmission/README.md), [Deluge](../src/Magpie.Extensions.Deluge/README.md), and [SABnzbd](../src/Magpie.Extensions.Sabnzbd/README.md) for downloads, [Jellyfin](../src/Magpie.Extensions.Jellyfin/README.md), [Plex](../src/Magpie.Extensions.Plex/README.md), and [Emby](../src/Magpie.Extensions.Emby/README.md) for media servers, and [MediaInfo (FFprobe)](../src/Magpie.Extensions.MediaInfo.FFProbe/README.md) for reading file details.

## Sign-in

[OpenID Connect](../src/Magpie.Extensions.OpenIdConnect/README.md) lets people sign in through an identity provider, such as Authelia. [LDAP](../src/Magpie.Extensions.Ldap/README.md) lets them sign in with their account from a directory, such as Active Directory.

To write your own, see the [developer guide](development/README.md#extensions).

---

[Documentation](README.md) | [Magpie overview](../README.md)
