from html.parser import HTMLParser
from urllib.parse import unquote, urlsplit


class Links(HTMLParser):
    def __init__(self):
        super().__init__()
        self.ids = set()
        self.urls = set()

    def handle_starttag(self, tag, attrs):
        attributes = dict(attrs)
        if attributes.get("id"):
            self.ids.add(attributes["id"])
        for key in ("href", "src"):
            if attributes.get(key):
                self.urls.add(attributes[key])


def verify(site):
    pages = {}
    for file in site.rglob("*.html"):
        parser = Links()
        parser.feed(file.read_text(encoding="utf-8"))
        pages[file] = parser
    failures = []
    for file, page in pages.items():
        for url in page.urls:
            parts = urlsplit(url)
            if parts.scheme or parts.netloc:
                continue
            path = unquote(parts.path)
            target = (file.parent / path).resolve() if path else file
            if target.is_dir():
                target /= "index.html"
            if not target.is_relative_to(site) or not target.is_file():
                failures.append((file.name, url))
            elif parts.fragment and target in pages and unquote(parts.fragment) not in pages[target].ids:
                failures.append((file.name, url))
    if failures:
        raise ValueError(f"{len(failures)} broken site links, including {failures[:10]}")
    print(f"Validated internal links across {len(pages)} pages.")
