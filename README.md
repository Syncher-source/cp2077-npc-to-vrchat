# Cyberpunk 2077 NPCs as VRChat avatars

A Unity editor tool that turns a Cyberpunk 2077 NPC from your own copy of the game into a VRChat avatar, and a
picture gallery to choose the NPC from.

Two of the Samurai groupies from Johnny's flashback (the quest "Love Like Fire"), first in Cyberpunk 2077, then as
VRChat avatars made with this tool:

![The two groupies in Cyberpunk 2077](docs/images/groupies_cyberpunk.png)

![The same two groupies as VRChat avatars](docs/images/groupies_vrchat.png)

## Private avatars only

The characters belong to CD PROJEKT RED. This repository contains no game meshes or textures: the tool reads them
from the game you own. Upload the avatars you make as **private** avatars, never public or cloneable, and do not
share the imported files. This project is not affiliated with or endorsed by CD PROJEKT RED or VRChat.

## What you need

- Cyberpunk 2077 installed (Phantom Liberty is optional; its NPCs need it).
- The [WolvenKit](https://github.com/WolvenKit/WolvenKit) console (tested with 9.1.0) and the .NET runtime it asks for.
- Unity 2022.3.22f1 with a VRChat avatar project (VRChat Creator Companion, Avatars SDK; tested with 3.10.6).
- Windows.

## How to use it

1. **Choose an NPC.** Open the gallery: <https://syncher-source.github.io/cp2077-npc-to-vrchat/>. It has one page
   per quest; each character shows a picture of every face it can take, with one button per outfit. A click on a
   button copies that NPC's ID, for example
   `base\characters\appearances\citizen\citizen__rich_wa.app / rich_14`.
2. **Install the tool.** Download `CP2077-NPC-to-VRChat.unitypackage` from the
   [latest release](https://github.com/Syncher-source/cp2077-npc-to-vrchat/releases/latest) and import it into your
   VRChat avatar project (Assets > Import Package > Custom Package). It adds editor scripts and three shaders
   under `Assets/CP2077`. (Or copy this repository's `Assets/CP2077` folder into the project.)
3. **Import.** Tools > CP2077 > Import NPC. Set the game folder and `WolvenKit.CLI.exe` once, paste the ID, press
   Import. About two minutes later `Assets/CP2077/<npc>/` holds the avatar's prefab and a scene with it, ready for
   the VRChat SDK's Build & Test or a private upload.

The gallery lists the characters that quests use (2,194 faces in 79 quests). Any other appearance of the game can
be imported too if you know its ID: `<the .app file's game path> / <the appearance name>`.

## What the importer does

- Extracts the NPC's meshes, rigs, textures and facial poses with WolvenKit.
- Rebuilds the materials by the game's own shader rules: skin tint and pores, hair colour, layered clothing
  materials composited layer by layer, metal, decals and tattoos.
- Builds one skeleton, a T-pose and a Unity humanoid avatar; removes the bones VRChat never moves; limits the skin
  to four bone weights per vertex.
- Bakes 15 visemes, blinking and a few expressions from the game's facial poses as blend shapes.
- Sets up the VRChat avatar: descriptor, eye look, lip sync, PhysBones on the game's hair and earring chains with
  head, neck and shoulder colliders, and rotation constraints for the forearm twist, upper-arm roll and shoulders.
- Writes a report with about thirty checks and a set of verification renders for every import.

## Limits

- Performance rank is usually **Very Poor**: the characters have 65,000 to 150,000 triangles and 20 to 35 material
  slots, and the tool does not reduce them.
- Tested on a handful of NPCs (average-build women, one man). Other body types and unusual outfits may need work.
- Clothes worn in layers can poke through each other, as some do in the game's own data.
- Hair that has no physics bones in the game moves rigidly with the head and body.
- Some fine material detail is not reproduced (logo microblends, subsurface scattering).
- No face tracking or eye tracking setup.

## What is in this repository

| Path | What |
|---|---|
| `Assets/CP2077/Editor` | the import tool's source: extraction, materials, skeleton and meshes, face shapes, avatar setup, checks |
| `Assets/CP2077/Shaders` | the three shaders the avatars use (skin, hair, double-sided cutout) |
| [Releases](https://github.com/Syncher-source/cp2077-npc-to-vrchat/releases) | the same code as a `.unitypackage` |
| branch `gh-pages` | the gallery (static pages and face pictures rendered from the game's characters) |

## Licence

The code is under the [MIT licence](LICENSE). Cyberpunk 2077, its characters and the pictures of them are
© CD PROJEKT S.A.
