# FlareSolverr with the Turnstile fix from FlareSolverr/FlareSolverr#1841, plus an early exit when
# Cloudflare keeps re-challenging. Stock v3.5.2 presses TAB+SPACE before Cloudflare has added the
# checkbox, so challenges time out (#1835).
FROM ghcr.io/flaresolverr/flaresolverr:v3.5.2 AS runtime
USER root
COPY --chmod=644 turnstile.py /app/turnstile.py
COPY patch.py /tmp/patch.py
RUN python /tmp/patch.py && rm /tmp/patch.py
USER flaresolverr
