#!/usr/bin/env python3
"""OpenAPI fuzz runner entry point and public Python import surface.

The implementation lives in ``scripts/openapi_fuzz_lib/`` (rules, seeder, host,
runner); this module re-exports every symbol so hooks, tests, and CI commands
continue to import and invoke ``scripts/openapi_fuzz.py`` unchanged.
"""
from __future__ import annotations

import pathlib
import sys

_SCRIPTS = str(pathlib.Path(__file__).resolve().parent)
if _SCRIPTS not in sys.path:
    sys.path.insert(0, _SCRIPTS)

from openapi_fuzz_lib.rules import *  # noqa: E402, F401, F403
from openapi_fuzz_lib.seeder import *  # noqa: E402, F401, F403
from openapi_fuzz_lib.seeder import _render_body  # noqa: E402, F401
from openapi_fuzz_lib.host import *  # noqa: E402, F401, F403
from openapi_fuzz_lib.runner import *  # noqa: E402, F401, F403
from openapi_fuzz_lib.runner import _merge  # noqa: E402, F401

if __name__ == "__main__":
    sys.exit(main())
