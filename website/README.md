# Dealer Dynamo website

The public website for Dealer Dynamo: a landing page and pages of product screens. It is plain HTML and CSS with no build step.

## Layout

| Path | Contents |
|---|---|
| `index.html` | The landing page |
| `screens.html` | Screens overview: one card per group of screens, linking to the group's page |
| `screens/<group>.html` | One page per group: a picture and a short description of each designed screen in it |
| `css/styles.css` | All styles, the track and the racing animation, and the screens pages |
| `images/` | The race car, flag tower, logo, favicon and icons (SVG), and the social share image (PNG) |
| `images/mockups/` | Full-size pictures of the screens (JPG), and 640 px wide thumbnails in `thumbs/` (JPG) |
| `robots.txt`, `sitemap.xml` | Search engine crawl files |

## The screens pages

The screens are shown with one picture per screen design, in eleven groups that follow the product's areas: signing in, the staff
console, viewing as a dealer, the dealership administration area, people, chat and the CRM (people and chat are built, not yet
released; the CRM's daily work screens are built and not yet released to dealers, and its showroom screens are being built).
Each screen has a heading, one to three sentences on what it is for, and a thumbnail that links to the full-size picture. All data in
the pictures is made-up demo data (Harbor Motors and other invented dealers, `example.com` addresses and fictional 555 phone numbers).

`screens.html` is the overview. It says how many screens there are in all, and has one card per group with the group's title, its
short introduction, its number of screens and one of its thumbnails. Each group has its own page in `screens/`, named after the
group's `id`:

| Page | Group | Screens |
|---|---|---|
| `screens/signing-in.html` | Signing in | 8 |
| `screens/staff-dealers.html` | Staff console: dealers | 17 |
| `screens/staff-texting.html` | Staff console: setting up texting | 6 |
| `screens/staff-email.html` | Staff console: setting up email | 6 |
| `screens/staff-limits-settings.html` | Staff console: contract limits and settings | 3 |
| `screens/viewing-as-a-dealer.html` | Viewing as a dealer | 6 |
| `screens/dealer-administration.html` | Dealership administration | 7 |
| `screens/people.html` | People | 33 |
| `screens/chat.html` | Chat | 34 |
| `screens/crm-daily-work.html` | CRM: daily work | 47 |
| `screens/crm-showroom.html` | CRM: showroom | 3 |
| | In all | 170 |

A group page has a breadcrumb back to the overview, the group's title and introduction, a heading with its number of screens, the
screens themselves (each an `<article class="screen">` with an `id`), and links to the previous and next group at the bottom. The
group pages sit one folder down, so their paths to the stylesheet, pictures and other pages start with `../`.

Until 14 Dec 2026 all the screens were on `screens.html` itself, and links to `screens.html#<group>` or `screens.html#<screen>` were
shared. A short script at the top of `screens.html` keeps those links working: it holds a list of every group and screen `id` of that
time with the page it is now on, and sends the visitor there. Without JavaScript the visitor stays on the overview, and an old
group link still lands on that group's card. A screen added later does not need to be added to the list; a screen moved to another
group does.

The pictures are taken from the HTML mockups made in the design tool (the `.dc.html` artboards; the earliest ones, including the
dealer list, are in `docs/design/admin-console/mockups/`). Each artboard was opened in headless Chrome at the artboard's own width (1280 px, or 720 px for
the sign-in pages) and captured at its full height. The design tool's wrapper is not needed: in a copy of the file, the `<x-dc>` and
`<helmet>` tags are unwrapped, the styles from `<helmet>` go into `<head>`, and the design tool's scripts are removed.

The CRM screens (from 20 Dec 2026, `screens/crm-daily-work.html` and `screens/crm-showroom.html`) are pictures of the built app itself rather than of hand-made
mockups: the production build is served as plain files, a Playwright script answers the API with made-up demo data and fixes the
clock, and each state is captured at 1280 px wide, trimmed to its content. The same run saves the rendered page, with the app's own
stylesheet, as the state's `.dc.html` artboard in `docs/design/crm/mockups/`, so the picture and the artboard match the screen as
built. That capture script is not in this repository (it was kept outside it while the screens were built), so a CRM picture cannot
be made again from the repository alone: a new capture needs a script written for it, as described here.

### Adding a screen

1. Capture the screen as above and save it as `images/mockups/<name>.jpg`, using a short kebab-case name such as `admin-usage`.
   All screen pictures are JPG, by the owner's choice, and stay in `images/mockups/`, whichever group they belong to. Save from
   the captured picture (never from an earlier JPG) at quality 30 with no chroma subsampling (4:4:4), progressive, with optimised
   Huffman tables (in Pillow: `quality=30, subsampling=0, progressive=True, optimize=True`). The owner chose quality 30 to keep
   the folder small: small text is a little soft at 100% and visibly noisy when zoomed. Do not use 4:2:0 subsampling, which
   blurs red text.
2. Save a thumbnail 640 px wide, keeping the proportions, as `images/mockups/thumbs/<name>.jpg`. Scale it down from the captured
   picture, not from a saved JPG, with Lanczos, and save it with the same settings at quality 75.
3. Open the group's page in `screens/` (for example `screens/people.html` for a People screen), copy an existing
   `<article class="screen">` and change its `id` (unique across all the screens pages), heading, description, the two image paths
   (they start with `../images/mockups/`), the `alt` text (one sentence on what the screen shows) and the thumbnail's `width` and
   `height`. Keep `loading="lazy"` and `decoding="async"`.
4. Update the counts: the "N screens" heading on the group's page, the count on the group's card in `screens.html`, and the total in
   the introduction of `screens.html` (and the table above).
5. Check the picture for anything that looks like real data (names, phone numbers, keys, ids, domains) before you publish it.

A new group needs a new page in `screens/` (copy a short one such as `screens/staff-limits-settings.html` and change its title,
description, canonical and Open Graph addresses, breadcrumb, heading and introduction), a card in `screens.html`, the previous and
next links of the groups on either side, and an entry in `sitemap.xml`.

`images/mockups/` is 13.27 MB with 170 screens: 8.45 MB of full-size pictures at quality 30 and 4.82 MB of thumbnails at
quality 75 (the fifty CRM screens take 4.64 MB). That is above the earlier 8 MB budget; the owner chose quality 30 over the 7.97 MB that quality 22 would give. At
quality 85, where small text stays clean, the first 167 screens came to 14.9 MB. Before adding pictures, trim empty space below a
screen, and keep the folder from growing more than the new screens need.

### Checking links

There is no build step and no link checker in the repository. Before publishing, check by hand or with a short script that every
`href` and `src` in every HTML file resolves to a file in this folder (and every `#anchor` to an `id` on its page), that each screen
`id` appears once across the `screens/` pages, and that every picture in `images/mockups/` is used by a screen.

## Preview locally

From this folder:

```
python3 -m http.server 8080
```

Then open <http://localhost:8080>.

## Deploy

Upload the contents of this folder to any static host. All paths are relative, so it also works from a sub-path.

The pages load the Racing Sans One, JetBrains Mono and Inter typefaces from Google Fonts.

## Before going live

The canonical URL, Open Graph tags, structured data, `robots.txt` and `sitemap.xml` all assume the site is served at `https://dealerdynamo.com/`. If the address differs, search and replace that URL in `index.html`, `screens.html`, the pages in `screens/`, `robots.txt` and `sitemap.xml`.
