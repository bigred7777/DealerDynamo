# Dealer Dynamo website

The public website for Dealer Dynamo: a landing page and a page of product screens. It is plain HTML and CSS with no build step.

## Layout

| Path | Contents |
|---|---|
| `index.html` | The landing page |
| `screens.html` | Screens: a picture and a short description of every designed screen of the product, in groups |
| `css/styles.css` | All styles, the track and the racing animation, and the screens page |
| `images/` | The race car, flag tower, logo, favicon and icons (SVG), and the social share image (PNG) |
| `images/mockups/` | Full-size pictures of the screens (PNG), and 640 px wide thumbnails in `thumbs/` (JPG) |
| `robots.txt`, `sitemap.xml` | Search engine crawl files |

## The screens page

`screens.html` shows one picture per screen design, under headings that follow the product's areas: signing in, the staff console,
viewing as a dealer, the dealership administration area and chat (in progress, designs for screens still being built). Each screen has
a heading, one to three sentences on what it is for, and a thumbnail that links to the full-size picture. All data in the pictures is
made-up demo data (Harbor Motors and other invented dealers, `example.com` addresses and fictional 555 phone numbers).

The pictures are taken from the HTML mockups made in the design tool (the `.dc.html` artboards; the earliest ones, including the
dealer list, are in `docs/design/admin-console/mockups/`). Each artboard was opened in headless Chrome at the artboard's own width (1280 px, or 720 px for
the sign-in pages) and captured at its full height. The design tool's wrapper is not needed: in a copy of the file, the `<x-dc>` and
`<helmet>` tags are unwrapped, the styles from `<helmet>` go into `<head>`, and the design tool's scripts are removed.

### Adding a screen

1. Capture the screen as above and save it as `images/mockups/<name>.png` (or `.jpg` at about quality 88, whichever is smaller),
   using a short kebab-case name such as `admin-usage`.
2. Save a thumbnail 640 px wide, keeping the proportions, as `images/mockups/thumbs/<name>.jpg`.
3. In `screens.html`, copy an existing `<article class="screen">` into the right group and change its `id`, heading, description, the
   two image paths, the `alt` text (one sentence on what the screen shows) and the thumbnail's `width` and `height`.
4. Check the picture for anything that looks like real data (names, phone numbers, keys, ids, domains) before you publish it.

Keep `images/mockups/` under about 6 MB.

## Preview locally

From this folder:

```
python3 -m http.server 8080
```

Then open <http://localhost:8080>.

## Deploy

Upload the contents of this folder to any static host. All paths are relative, so it also works from a sub-path.

The page loads the Racing Sans One, JetBrains Mono and Inter typefaces from Google Fonts.

## Before going live

The canonical URL, Open Graph tags, structured data, `robots.txt` and `sitemap.xml` all assume the site is served at `https://dealerdynamo.com/`. If the address differs, search and replace that URL in `index.html`, `screens.html`, `robots.txt` and `sitemap.xml`.
