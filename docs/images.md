# Pictures

For the operator who fills the picture folder.

A *slot* is a place where the website or the launcher draws one picture of the original screens. The repository holds no pictures: a slot is a labelled box until you supply its file, and without `page-bg` the page is plain black.

## How it works

- The website reads the folder named by `IMAGES_DIR`. On the VPS that is `SERVER_DIR/images` ([deploy.md](deploy.md#the-community-server) has the upload commands).
- One file per slot, named `<key>.<png|jpg|jpeg|gif|webp|webm>`. The key is the slot's name in lower case, with every run of characters outside `a-z` and `0-9` made one `-` and none at either end: the slot `species-Alpine Ibex` is the file `species-alpine-ibex.png`.
- A `.webm` plays in the slot as a muted looping video. SVG is not served, because an SVG opened directly from the site can run script.
- If one slot has several files, the first in name order is served, so a `.jpg` or `.png` beats a `.webp`.
- The website reads the folder once at start: after changing files, run `docker compose restart web`. A launcher with a `server_url` takes its pictures from the website, starting each time it is opened.
- A player's own picture, imported from their backup, is no slot and does not belong in this folder ([server.md](server.md#avatars)).
- The event banner is shown as a strip 112 px high out of 220: the top and bottom are cut, so keep the lettering and the subject in the middle. "Open" sits over its bottom right corner.

## Missing pictures

This lists the slots that have no file:

```
curl -s https://<site>/images-missing.json
```

Each missing slot comes with its main size (empty where the page sets it) and the page that draws it. Store pictures and the avatar ids of your account are listed only for a signed-in player, so also open the address in a browser where you are signed in. The reply can be up to an hour old; restarting `web` refreshes it.

The list is not complete:

- Names that come from a player's profile (trophies, animals, badges and the like) appear under `seenWithoutFile` only after a page has drawn them. The website keeps this in memory, so read it before you restart `web`.
- `reserve-<NN>-<event>`, the event badge of a reserve, is never listed: check these files by hand before an event.
- Of the event banners, backgrounds and scenes only the `halloween_2026` banner and background are listed. The others show under `seenWithoutFile`, once a page has drawn them.

## Smaller pictures

`shrink.py` writes smaller copies into another folder and never changes the folder it reads. It needs Python and Pillow.

```
python tools/images/shrink.py <pictures-dir> <out-dir> [--quality 85] [--scale 2]
```

It writes a `.webp` for each `.png` or `.jpg` that it can make at least 10 % smaller. `report.tsv` lists every file and `replace.txt` lists the originals that the new files replace. The maps, the markers, the reserve badges and `page-bg` are re-encoded but never scaled down.

To shrink the live folder:

1. Pull a copy to a PC: `ssh … docker compose exec -T web tar -C /images -cf - . | tar -xf -`. Keep a second, untouched copy: it is the only way back.
2. Run `shrink.py` on the copy.
3. Upload the new files into `SERVER_DIR/images`.
4. Delete the files listed in `replace.txt` on the server, or the website keeps serving them. **Keep every `avatar-<id>.png`**: the game reads that PNG from this folder itself.
5. `docker compose restart web`, then look at a few pages in the launcher and on the site.

Never upload a folder of originals as it is: run `shrink.py` on it first, or the large files are served again.

When the avatar list gains ids, copy their 256-pixel pictures from a saved copy of the avatar host into `<images_dir>/avatars/256/` (or add `avatar-<id>.png`, which wins on the game's host); no restart is needed, and the missing-pictures list does not report them.

The landing page's video has its own tool, which needs ffmpeg:

```
tools/images/shrink-video.py <bg-hero.webm> <out.webm> [--crf 38] [--width 1000]
```

## Inventory

Which picture of the original fills which slot. **original** means the original's picture for that place, with no file name recorded here. **not recorded** means nothing here says where the picture comes from. The "sample site" is the website without a community server.

| Slot name or pattern | Source picture, or why there is none |
|---|---|
| `logo-large`, `logo-bar`, `logo-hero`, `logo-landing`, `logo-splash`, `logo-rating-<1-4>` | original |
| `bg-hero` | the original landing page's background video `landing_page_video.webm`, saved as `bg-hero.webm` |
| `page-bg` | the original's `main_page_background2.jpg` |
| `browser-bg`, `frame-leather`, `signup-bg-<1-5>`, `gift-frame`, `paper-notice`, `icon-store`, `recruit-hero` | original |
| `gift-shotgun`, `gift-licenses`, `gift-membership` | `gift_shotgun`, `gift_licenses` and `gift_gun_membership` from the original's signup pages 2, 3 and 4 |
| `avatar-default`, `avatar-<NN>`, `avatar-locked` | original |
| `avatar-<id>` | the game's avatar pictures: `avatar-1000000` to `avatar-1000017`, `avatar-1001000` to `avatar-1001017`, `avatar-1002000` to `avatar-1002017`, and `avatar-1000024` (sold in the store) |
| `profile-banner` | none: it shows the player's latest kill, and pictures uploaded by players are never used to fill a slot |
| `photo-<id>` | none: a player's gallery, and pictures uploaded by players are never used to fill a slot |
| `profile-bg-<name>` | original: `exploration_1` to `6`, `species_1` to `6`, `weapons_1` to `6` and a holiday banner |
| `polaroid-back`, `polaroid-front` | original |
| `video-<id>` | the video site's `0.jpg` thumbnail of the help page's video. `v1` and `v12` to `v19` were matched by title; `v2` to `v8` only by section and position, so they are less certain. `v9` to `v11` stay empty: those videos are deleted, and their thumbnails with them |
| `video` | none: the original embedded a video player, with no picture |
| `news-default` | none: there was no picture among the operator's files |
| `competition-hero-170039`, `competition-hero-170031`, `competition-hero-170026` | original, cropped to fill the slide: the pictures of the first three news posts. A post can name any slot ([server.md](server.md#news)) |
| `help-banner`, `help-hero` | the visible part (940x250) of the original's tutorial cover, cut out before use |
| `help-dm-<interface, levels, cycle, achievements, rewards, resume-buy, resume-use>`, `reward-<day>` | original |
| `paw-badge-easy`, `paw-badge-medium` | `mission_icon_easy_02` and `mission_icon_medium_02` |
| `paw-badge-hard` | not recorded |
| `dm-resume-streak` | `items/256/daily_missions_resume_streak.png` |
| `dm-protection` | `missions/shield_icon.png` (not `shield_icon_small.png`) |
| `mission-giver-<alias>` | the original's portrait of the character. `<alias>` is the server's alias with `_` as `-`: `vera-herzschlag`, `buck-williams`, `angelica-rodriguez`, `harley-lovegrove`, `clinton-douglas`, `igsivalitaq`, `laura-francese`, `taxidermist-max` |
| `mission-species-<species>-m`, `-f` | `missions/species/males/daily_missions_<species>.jpg` and `missions/species/females/daily_missions_<species>.jpg`. Both folders use the same file names, so do not copy them into one without renaming. `<species>` is the species define in lower case, with `_` as `-` in the slot name |
| `competition-<board, weight>` | original |
| `competition-hero-<id>` | the original's picture of the competition's species. Competitions for species 54, 55 and 57 (Axis Deer, Fallow Deer, Wood Grouse) stay empty: the original had none |
| `item-<id>` | sample site only, stand-ins: a real picture of the same kind of item, not of that item |
| `bundle-<id>` | original |
| `store-item-<id>` | `items/256/<image>.png`, where `<image>` is the item's `image` field in the original's item table |
| `store-bundle-<id>` | the bundle's own `image`, else its first item's |
| `em-pack`, `em-pack-<ems>` | original |
| `membership-starter` | the original's Wayfarer card |
| `membership-special`, `membership-basic` | none: the original had several special cards and one basic card per length, and the sample site cannot tell them apart |
| `reserve-<NN>` | the coloured row of the original's permit sprite, its cells in the order of the reserve ids |
| `reserve-<NN>-<event>` | not recorded. For `halloween_2026` the reserves are `01`, `02`, `03`, `09` and `10` (file `reserve-01-halloween-2026`); a reserve without a file keeps the normal badge |
| `event-<event>-banner`, `-background`, `-scene` | not recorded. The Christmas event's key has no year (`event-christmas-banner`), so a later year shows the same files until you replace them. Without a `-scene` file the background is used. Sizes: banner 1220×220, background 1000×701, scene 1920×1080 |
| `event-<event>-animal-<key>` | not recorded; the keys are the ones of the event's `animals` list ([server.md](server.md#seasonal-events)), and `src/Ui/AssetSlots.cs` lists the slots |
| `event-christmas-present-<colour>` | not recorded; colours `red`, `green`, `blue`, `silver`, `purple`, `golden` |
| `trophy-halloween-2026-campaign-<turquoise, hematite, bronze, silver, gold>`, `trophy-halloween-2026-mission` | not recorded. The window lays them out at 188×188 (campaign), 116×116 (mission) and enlarges them on large screens, so use square pictures at least that large. The profile's trophies tab draws them at 147×147, so make none smaller than that |
| `trophy-halloween-2026-comp-bronze`, `-comp-silver` | none: not in the operator's files |
| `trophy-christmas-2026-campaign-<turquoise, hematite, bronze, silver, gold>`, `trophy-christmas-2026-mission`, `trophy-christmas-2026-daily`, `trophy-christmas-2026-comp-<gold, silver, bronze>` | not recorded. Keep a `trophy-christmas-mission` file too: older trophies of players still point at it. The window lays them out at 188×188 (campaign), 116×116 (mission), 104×104 (daily) and 80×80 (competition) and enlarges them on large screens, so use square pictures at least that large. The profile's trophies tab draws them at 147×147, so make none smaller than that |
| `map-<NN>` | cut from the original's one world map (zoom 5 tiles stitched to the square from -16384 to 16384): the reserve's border plus a 6 % margin, as a square, slid inward at the world's edge. Scale to at most 1500 px a side by hand. It must be the same box the server uses for marker positions ([server.md](server.md#the-launch-map)) |
| `map-world` | the same world map as a whole, scaled by hand to at most 1500 px a side |
| `marker-<kind>` | on the reserve maps and in the launch map's list of items: the original's map marker sprite, one 32x32 cell a kind: `lodge`, `tent`, `campsite`, `tower`, `interest`, `bait` (the barrel), `feeder` (the broadcast feeder), `treestand`, `tripod`, `deployabletower` (the deployable hunting tower), `groundblind`, `waterfowlblind`, `climbing` (the climbing gear), `caller` (the electronic caller), `decoy` (a decoy with no picture of its own: the sprite's duck), `tripodrest` (the rifle tripod rest), `target` (the deployable target), `shootingmat`, `flag` (a marker flag of no known colour: the red one), `powerline`, `windturbine` |
| `marker-<kind>-<variant>` | the sprite's cell of its own for one item of a kind: `tent-heated`, `treestand-dual` and `tripod-dual` (two hunters), `feeder-mineral` (the goat mineral feeder), `deployabletower-building` and `-removing` (a tower while it is built or taken down), `flag-red`, `-blue`, `-black`, `-orange`, `-yellow`, `-white`, and the decoys `decoy-duck`, `-goose`, `-turkey` (also the wood grouse decoy), `-motion-1` and `-motion-2` (the two motion predator decoys), and `interest-archaeology` (an archaeology site). Without one the marker shows `marker-<kind>`, then the icon |
| `marker-<kind>-active`, `marker-<kind>-<variant>-active` | the sprite's second, red row; optional |
| `species-<name>` | original. For Blacktail Deer, Mule Deer, Whitetail Deer, Roe-bit, Wendigo and Werewolf: `statistics/<species define in lower case>.png`, though the slot uses the display name |
| `rank-<animals, weapons, collectables>`, `rank-score` | original (`rank-score` is the hunter score icon) |
| `rank-<id>` | original; `<id>` is the game's rank id |
| `ribbon-<turkey, fox, bear, elk, moose>` | the original's collector ribbons |
| `ach-animals`, `ach-weapons`, `ach-exploration` | cells of the original's icon sprite: the stag (`cat0`), the bullets (`cat1`), the compass (`cat2`) |
| `ach-day-mission` | none: the sprite has no icon for it (its paw cell is not one; the original never used it) |
| `ach-icon-<icon>` | the achievement's own `icon_url` picture |
| `ach-badge-<title>` | original animal and challenge badges. The live site uses the recorded English title, so `ach-badge-assassin`; the sample site calls that challenge Quick Draw and needs a second copy. `1 Rifle A (Standard)` is a stand-in; `Early Bird` is not in the original |
| `skill-<name>` | original; weapon skills by the weapon category in the name. `i1` (semi-automatic rifles), `k1` and `l1` (air rifles) stay empty: the original's only icon of that kind belongs to another skill or category |
| `statistics-<define>` | `statistics/<define>.png`, define in lower case. `sasquatch` has none |
| `animal-<define>-<gender>-<texture>` | the original's picture of that species, gender and coat. The lynx files must be renamed to the define `lynx_eurasian`. A shed antler is `animal-<define>-male-common`. The dogs, the T. rex and the sasquatch have none |
| `trophy-<name>` | sample site only. `Competition Trophy` slots are stand-ins (a real competition trophy each); the plain `Trophy <n>` slots stay empty, because nothing says which trophy they are |
| `trophy-<image>` | the trophy picture with the file name `<image>` |
| `dog-skill-<skill>-<level>` | `dogskills/<define>_<value>.png`: `<skill>` is the define without `DOG_SKILL_`, `<level>` the value |
| `dog-trophy-ribbon-<n>` | none: the original's ribbon picture is not in the operator's files |
| `weapon-<name>`, `ammo-<name>` | sample site only: stand-ins of the same kind of weapon, and the ammunition the game's item table lists as fitting it |
| `collectable-<name>` | a 30 px window of the original's collectable sprite, placed by its `.collectable_<define>` rules; the slot uses the display name. The three old aboriginal knives share one picture. The common mushroom is `ranks/collectibles/common_mush.png`. The gold nugget has none |
| `sheet-logo`, `sheet-logo-bc` | the original's two score-sheet logos; `-bc` is the one for its record-book species |
| `sheet-sponsors` | the original's sponsor picture: Nosler, Anschütz and TenPoint side by side in one file |
| `antler-diagram-<species>` | only the typical whitetail, mule, blacktail and Sitka deer. Mule: `antlers_mule.png`; the others are not recorded |
| `antler-guide-<species>` | the original's scoring pictures. Most are saved there as `<define>.png`; others as `tusks_feral_hog.png`, `tusks_wild_boar.png`, `antlers_bighorn_sheep.png`, `horns_alpine_ibex.png` and `antlers_reindeer.png`. Name each by its slot: whitetail, mule and blacktail deer end in `-typical` or `-non-typical`, the wendigo's in `-male` or `-female`; water buffalo and banteng use `antler-guide-bison`, sambar and rusa deer `antler-guide-sambar-and-rusa-deer` |
