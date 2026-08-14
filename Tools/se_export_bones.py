"""
se_export_bones.py - dump a Blender armature in the shapes Space Engineers needs.

WHY THIS EXISTS
    A custom SE creature has to name its bones in several places, and one of them
    (RagdollBonesMappings) is a parent/child BoneSet per bone. The vanilla spider has
    31 of them. Hand-transcribing that from a rig is tedious and a single typo fails
    silently - SE does not validate bone names, the feature just stops working.

    So this generates them instead.

HOW TO RUN
    In Blender:  Scripting workspace -> New -> paste -> Run Script.
                 On Windows also open Window > Toggle System Console to see output,
                 or just read the .txt file it writes.

    Headless:    blender --background my.blend --python se_export_bones.py

WHAT IT WRITES
    A .txt next to the .blend (or your home dir if unsaved) containing:
      1. Summary + unit sanity check
      2. Bone hierarchy tree
      3. Flat bone list
      4. Guesses for ModelRootBoneName / HeadBone / SpineBone
      5. A ready-to-paste <RagdollBonesMappings> block
      6. A ready-to-paste <FootIkChains> block
      7. Action names (AnimStack hints - see the caveat in the output)

    Everything is also printed to the console.

NOTE ON GENERATED VALUES
    CollisionRadius is a heuristic from bone length. It is a starting point for the
    ragdoll to not look absurd, not a considered physics setup. Expect to tune it.
"""

import os
import re

import bpy


# Bones whose names match these get treated as feet for the IK chain block.
FOOT_PATTERNS = (r"ankle", r"foot", r"toe", r"paw", r"tarsus", r"heel")
HEAD_PATTERNS = (r"head", r"skull", r"cranium")
SPINE_PATTERNS = (r"spine", r"chest", r"thorax", r"torso", r"abdomen", r"body")
ROOT_PATTERNS = (r"^root", r"rootnode", r"^origin", r"^base")

# CollisionRadius = bone length * this, clamped. Vanilla spider runs 0.1 for legs
# up to 0.35 for the body, on bones of roughly 0.4-1.4m.
RADIUS_FROM_LENGTH = 0.25
RADIUS_MIN = 0.05
RADIUS_MAX = 0.40

INDENT = "    "


def matches(name, patterns):
    low = name.lower()
    return any(re.search(p, low) for p in patterns)


def find_armatures():
    return [o for o in bpy.data.objects if o.type == "ARMATURE"]


def world_length(obj, bone):
    """Bone length in world units, so object scale is accounted for."""
    head = obj.matrix_world @ bone.head_local
    tail = obj.matrix_world @ bone.tail_local
    return (tail - head).length


def collision_radius(length):
    r = length * RADIUS_FROM_LENGTH
    return round(max(RADIUS_MIN, min(RADIUS_MAX, r)), 3)


def hierarchy_lines(bones, out, bone=None, depth=0):
    """Depth-first tree, children sorted for stable diffs between runs."""
    if bone is None:
        roots = sorted([b for b in bones if b.parent is None], key=lambda b: b.name)
        for r in roots:
            hierarchy_lines(bones, out, r, 0)
        return

    out.append(INDENT * depth + bone.name)
    for child in sorted(bone.children, key=lambda b: b.name):
        hierarchy_lines(bones, out, child, depth + 1)


def guess(bones, patterns, fallback=""):
    for b in bones:
        if matches(b.name, patterns):
            return b.name
    return fallback


def build_report(obj):
    bones = list(obj.data.bones)
    bones_sorted = sorted(bones, key=lambda b: b.name)
    lines = []

    scale = obj.matrix_world.to_scale()
    unit_scale = bpy.context.scene.unit_settings.scale_length

    lines.append("=" * 78)
    lines.append("SPACE ENGINEERS BONE EXPORT")
    lines.append("=" * 78)
    lines.append("blend       : %s" % (bpy.data.filepath or "<unsaved>"))
    lines.append("armature obj: %s" % obj.name)
    lines.append("armature data: %s" % obj.data.name)
    lines.append("bone count  : %d" % len(bones))
    lines.append("object scale: (%.4f, %.4f, %.4f)" % (scale.x, scale.y, scale.z))
    lines.append("unit scale  : %.4f" % unit_scale)

    if abs(scale.x - 1.0) > 0.001 or abs(scale.y - 1.0) > 0.001 or abs(scale.z - 1.0) > 0.001:
        lines.append("")
        lines.append("!! Object scale is not 1.0. Apply scale (Ctrl+A) before exporting,")
        lines.append("!! or the creature will be the wrong size in game and the generated")
        lines.append("!! CollisionRadius values below will be wrong too.")

    roots = [b for b in bones if b.parent is None]
    if len(roots) > 1:
        lines.append("")
        lines.append("!! %d root bones found: %s" % (len(roots), ", ".join(sorted(b.name for b in roots))))
        lines.append("!! SE expects a single root. ModelRootBoneName can only name one.")

    # ---------------------------------------------------------------- hierarchy
    lines.append("")
    lines.append("-" * 78)
    lines.append("1. HIERARCHY")
    lines.append("-" * 78)
    tree = []
    hierarchy_lines(bones, tree)
    lines.extend(tree)

    # -------------------------------------------------------------- flat list
    lines.append("")
    lines.append("-" * 78)
    lines.append("2. FLAT BONE LIST")
    lines.append("-" * 78)
    for b in bones_sorted:
        lines.append("%-40s parent=%s  len=%.3f" % (
            b.name,
            b.parent.name if b.parent else "<none>",
            world_length(obj, b)))

    # --------------------------------------------------------------- guesses
    root_guess = guess(bones_sorted, ROOT_PATTERNS, roots[0].name if roots else "")
    head_guess = guess(bones_sorted, HEAD_PATTERNS)
    spine_guess = guess(bones_sorted, SPINE_PATTERNS)

    lines.append("")
    lines.append("-" * 78)
    lines.append("3. SUGGESTED Characters_*.sbc FIELDS  (guesses - verify these)")
    lines.append("-" * 78)
    lines.append("<!-- WARNING: ModelRootBoneName is very likely NOT the bone below.")
    lines.append("     Vanilla creatures use RootNode - a transform-free root that the")
    lines.append("     FBX exporter generates ABOVE the armature, so it does not exist")
    lines.append("     in Blender and this script cannot see it. Pointing this field at")
    lines.append("     a real bone makes SE apply that bone's own transform as the model")
    lines.append("     root, which looks like the model being stretched and upside down")
    lines.append("     in game while its bounding box measures correctly.")
    lines.append("     Check the built .mwm for a RootNode bone and prefer it. -->")
    lines.append("<ModelRootBoneName>RootNode</ModelRootBoneName>   <!-- topmost bone was: %s -->" % root_guess)
    lines.append("<HeadBone>%s</HeadBone>" % head_guess)
    lines.append("<SpineBone>%s</SpineBone>" % spine_guess)
    if not head_guess or not spine_guess:
        lines.append("")
        lines.append("(blank entries mean no bone name matched the usual keywords -")
        lines.append(" pick them by hand from the list above)")

    # ------------------------------------------------------- ragdoll mappings
    lines.append("")
    lines.append("-" * 78)
    lines.append("4. <RagdollBonesMappings>  (paste into Characters_*.sbc)")
    lines.append("-" * 78)
    lines.append("<RagdollBonesMappings>")
    emitted = 0
    for b in bones_sorted:
        if b.parent is None:
            continue  # a BoneSet needs a parent/child pair
        lines.append("    <BoneSet>")
        lines.append("        <Name>%s</Name>" % b.name)
        lines.append("        <Bones>%s %s</Bones>" % (b.parent.name, b.name))
        lines.append("        <CollisionRadius>%s</CollisionRadius>"
                     % collision_radius(world_length(obj, b)))
        lines.append("    </BoneSet>")
        emitted += 1
    lines.append("</RagdollBonesMappings>")
    lines.append("")
    lines.append("(%d BoneSets; root bones are skipped as they have no parent to pair with)"
                 % emitted)

    # ------------------------------------------------------------ foot ik
    feet = [b for b in bones_sorted if matches(b.name, FOOT_PATTERNS)]
    lines.append("")
    lines.append("-" * 78)
    lines.append("5. <FootIkChains>  (paste into AnimationControllers/AC_*.sbc)")
    lines.append("-" * 78)
    if not feet:
        lines.append("No bones matched %s." % (", ".join(FOOT_PATTERNS),))
        lines.append("Edit FOOT_PATTERNS at the top of this script, or write the block by hand.")
    else:
        lines.append("<FootIkChains>")
        for b in feet:
            # Chain length = how many bones up from the foot the solver may move.
            # Cap at 4, which is what the vanilla six-legged spider uses.
            depth = 0
            walk = b
            while walk.parent is not None and depth < 4:
                depth += 1
                walk = walk.parent
            lines.append("    <FootIkChain>")
            lines.append("        <FootBone>%s</FootBone>" % b.name)
            lines.append("        <ChainLength>%d</ChainLength>" % max(1, depth))
            lines.append("        <AlignBoneWithTerrain>false</AlignBoneWithTerrain>")
            lines.append("    </FootIkChain>")
        lines.append("</FootIkChains>")
        lines.append("")
        lines.append("(%d foot bones matched)" % len(feet))

    # --------------------------------------------------------------- actions
    lines.append("")
    lines.append("-" * 78)
    lines.append("6. ACTIONS  (hints for <AnimationName> AnimStack IDs)")
    lines.append("-" * 78)
    actions = sorted(a.name for a in bpy.data.actions)
    if not actions:
        lines.append("No actions in this file.")
    else:
        for a in actions:
            lines.append("    %s" % a)
    lines.append("")
    lines.append("CAVEAT: these are Blender action names, NOT confirmed AnimStack IDs.")
    lines.append("The AnimStack name is written by the FBX exporter and is often derived")
    lines.append("from the action or take name, but not always - vanilla SE uses names")
    lines.append("like 'AnimStack::Sabiroid_rig_2012_rotated180' that match no clip name,")
    lines.append("and it uses TWO different ones across a single creature.")
    lines.append("Confirm each exported .mwm with Tools\\VRageEditor\\ModelViewer.bat")
    lines.append("before trusting these in AC_*.sbc <AnimationName> fields.")

    lines.append("")
    lines.append("=" * 78)
    return "\n".join(lines)


def output_path(obj):
    if bpy.data.filepath:
        base = os.path.dirname(bpy.data.filepath)
    else:
        base = os.path.expanduser("~")
    safe = re.sub(r"[^A-Za-z0-9_.-]", "_", obj.name)
    return os.path.join(base, "se_bones_%s.txt" % safe)


def main():
    armatures = find_armatures()

    if not armatures:
        print("se_export_bones: no armature objects in this file.")
        return

    if len(armatures) > 1:
        print("se_export_bones: %d armatures found; writing one report each: %s"
              % (len(armatures), ", ".join(o.name for o in armatures)))

    for obj in armatures:
        report = build_report(obj)
        path = output_path(obj)

        try:
            with open(path, "w", encoding="utf-8") as fh:
                fh.write(report)
            written = path
        except Exception as exc:  # noqa: BLE001 - report and keep going
            written = "<failed: %s>" % exc

        print(report)
        print("")
        print("se_export_bones: written to %s" % written)


main()
