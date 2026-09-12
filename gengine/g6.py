"""Reader profile for PlayMechanix G6 ``LB02`` resource files.

G6 retains G5's container, resource table, texture, and Disp5 layouts.  The
observed generation changes key animation records to a compact 44-byte form
and permits an unterminated, open-ended final ``tmp`` load block.
"""

from __future__ import annotations

from .g5 import G5File


class G6File(G5File):
    """Bounds-checked G6 reader using the shared LB02 parser profile."""

    ENGINE_GENERATION = 6
    ANIMATION_KEY_LAYOUT = "g6"
    ALLOW_OPEN_ENDED_LAST_BLOCK = True

