# Embedded field-descriptor schemas

Field-descriptor schemas are normally string literals: connector config in `ServiceDefinitionSeeder`,
per-submission options on the `ConnectorDescriptor` in `ServiceCollectionExtensions`. A schema goes
here instead when its option lists are too large to keep readable inline. Files matching
`*.schema.json` are embedded resources (see the `.csproj`); `EmbeddedSchema.Load` reads and compacts
them, so the pretty-printed form here is purely for review.

The format is the same field-descriptor JSON used everywhere else: an object keyed by field name.
Two conventions matter here:

- **`options`**: a flat, order-preserving list of `{ value, label, group? }`. The client renders a
  `<select>`, grouping consecutive entries that share a `group` into an `<optgroup>`;
  `ConfigSchemaValidator` rejects any value not in the list. `placeholder` labels the blank "not set"
  choice.
- **Keys starting with `$`** are metadata, not fields. Both the validator and the client skip them,
  which is what makes `$comment` below safe.

## furaffinity-post-options.schema.json

These describe an individual **submission**, not the account, so they are the FurAffinity connector
descriptor's `PostOptionsSchema` rather than its config schema: the compose form renders them once per
selected FurAffinity target, and the chosen values are stored on the `PostTarget` and applied over the
connector's config at delivery. (They were connector settings before, see `DeliverTargetHandler`
`EffectiveConfig`, which strips values left behind by that arrangement.)

`Category` (`cat`), `Theme` (`atype`), `Species` and `Gender` are numeric IDs chosen from fixed lists
on FurAffinity's own submission form, so they can be mirrored verbatim. `FolderIds` cannot: gallery
folders belong to an individual account, so it stays a free-text field. `Feature` applies only to
journals (a post with no image) and features the journal on the profile when set to `true`.

Leaving a field unset is valid: the Node connector then applies FurAffinity's own defaults (`cat=1`,
`atype=1`, `species=1`, `gender=0`), which is why those values must stay selectable.

These lists change only when FurAffinity changes its form. To refresh one, log in, open
<https://www.furaffinity.net/submit/finalize/>, and run the matching snippet in the browser console
(adapted from [PostyBirb](https://github.com/mvdicarlo/postybirb), which mirrors the same lists):

```js
// name: 'cat' for Category, 'atype' for Theme, 'species' for Species, 'gender' for Gender
const name = 'cat';
JSON.stringify(
  [...document.querySelector(`select[name='${name}']`).options].map((o) =>
    o.parentNode?.label
      ? { value: o.value, label: o.label, group: o.parentNode.label }
      : { value: o.value, label: o.label },
  ),
);
```

Paste the result over that field's `options` array. Values are strings, and order is preserved as-is
from the form. Removing an ID that posts already reference will make a "post again" of one of those
fail validation: check `ConfigSchemaValidator`'s option check before dropping entries.

## kofi-post-options.schema.json

Ko-fi's per-post audience choice, on the Ko-fi connector descriptor's `PostOptionsSchema`. The option
values are the site's own audience identifiers (from PostyBirb's Ko-fi module).

## toyhouse-post-options.schema.json

Same arrangement as FurAffinity's: these describe an individual image upload, so they live on the
Toyhouse connector descriptor's `PostOptionsSchema`. `AuthorizedViewers`, `PublicViewers`, and
`Watermark` are fixed option IDs from Toyhou.se's own upload form (taken from PostyBirb's Toyhouse
driver, not scraped; unlikely to change). Images are attached to character pages rather than a standalone gallery, so `CharacterIds` is required and
free-text for the same reason FurAffinity's `FolderIds` is: characters belong to an individual
account, with no static list to mirror.

## artconomy-post-options.schema.json

Artconomy's per-submission choices from the site's upload form: `CreditAsArtist` (`false` files the
piece in the user's collection instead of crediting them), `Private` and `DisableComments`.

## sofurry-post-options.schema.json

`Type` is one of SoFurry's API image type ids (the category is the id rounded down to ten),
`Privacy` its visibility levels. `FolderIds` is free text because folders belong to the account; the
connector checks them against the account's folders before posting. `AllowComments`,
`AllowDownloads`, `WorkInProgress` and `PixelPerfect` map to the API's submission flags.

## deviantart-post-options.schema.json

Mapped onto `/stash/submit` and `/stash/publish`. `Mode` set to `stash` uploads to Sta.sh without
publishing. `GalleryIds` is free text (gallery folder UUIDs belong to the account). `NoAi` and
`AiGenerated` leave the account default when unset.

## inkbunny-post-options.schema.json

Mapped onto `api_editsubmission.php`. `Type` is one of the API's image submission type ids (unset is
`1`, Picture/Pinup). `Nudity`, `Violence`, `SexualThemes` and `StrongViolence` are the content tags
`tag[2]` to `tag[5]`; setting any of them replaces the tags the connector derives from the post's
rating. `NotifyWatchers` set to `false` sends `visibility=yes_nowatch`. `Scraps`, `FriendsOnly` and
`BlockGuests` map to `scraps`, `friends_only` and `guest_block`.

## studiofed-post-options.schema.json

Mapped onto `posts.create` in `@studiofed/client`. `Visibility` offers `unlisted` and `followers`
(unset is `public`). `License` is one of Studiofed's licence codes (unset is the account's default).
`ContentWarning` is free text up to Studiofed's 500 characters and marks the post sensitive.

## VideoAsGif (shared)

The GIF-capable image-only platforms (FurAffinity, Toyhouse, Ko-fi, Artconomy, SoFurry, DeviantArt)
each end with the same `VideoAsGif` field: `"true"` converts an attached video to a silent GIF for that
target (connectors-node `src/media/video-as-gif.ts`). Keep its value and wording identical across the
files, since the compose form checks for it by name.

