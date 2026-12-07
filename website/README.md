# Dealer Dynamo website

The public landing page for Dealer Dynamo. It is plain HTML and CSS with no build step.

## Layout

| Path | Contents |
|---|---|
| `index.html` | The landing page |
| `css/styles.css` | All styles, the track and the racing animation |
| `images/` | The race car, flag tower, logo, favicon and icons (SVG), and the social share image (PNG) |
| `robots.txt`, `sitemap.xml` | Search engine crawl files |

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

The canonical URL, Open Graph tags, structured data, `robots.txt` and `sitemap.xml` all assume the site is served at `https://dealerdynamo.com/`. If the address differs, search and replace that URL in `index.html`, `robots.txt` and `sitemap.xml`.
