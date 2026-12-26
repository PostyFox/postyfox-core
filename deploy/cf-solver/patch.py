"""Applies PostyFox's changes to FlareSolverr at image build. Fails if an anchor has moved upstream."""
from pathlib import Path

PATH = Path("/app/flaresolverr_service.py")
EDITS = [
    # FlareSolverr/FlareSolverr#1841: click the checkbox itself before trying the keyboard.
    ("from sessions import SessionsStorage\n",
     "from sessions import SessionsStorage\nfrom turnstile import click_checkbox\n"),
    ("def click_verify(driver: WebDriver, num_tabs: int = 1):\n",
     "def click_verify(driver: WebDriver, num_tabs: int = 1):\n"
     "    if click_checkbox(driver):\n"
     "        return True\n\n"),
    # Ours: from an IP it distrusts, Cloudflare accepts each click and challenges again until the timeout.
    # connectors-node matches "keeps re-challenging" (challenge-solver.ts).
    ("    attempt = 0\n    if challenge_found:\n",
     "    attempt = 0\n    clicks = 0\n    if challenge_found:\n"),
    ("                click_verify(driver)\n",
     "                if clicks >= 3:\n"
     "                    raise Exception(f'Cloudflare keeps re-challenging after {clicks} checkbox clicks.')\n"
     "                if click_verify(driver):\n"
     "                    clicks += 1\n"),
]

source = PATH.read_text()
for old, new in EDITS:
    if source.count(old) != 1:
        raise SystemExit(f"expected exactly one match for {old!r}, found {source.count(old)}")
    source = source.replace(old, new)
compile(source, str(PATH), "exec")
PATH.write_text(source)
