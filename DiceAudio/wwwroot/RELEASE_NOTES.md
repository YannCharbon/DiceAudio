# Release notes

Sixth release of DiceAudio. It makes scenes and scenarios easier to reuse: a whole scenario can be saved
to the catalogue and added to any scenario group, a scene can play another scene as one of its layers,
and the steps of a linear scene can now repeat in a loop.

### New

- **Save a scenario to the catalogue**
  The bookmark button of a scenario saves a copy of it to the catalogue, in the new Scenarios tab. In any
  scenario group, Add from catalogue opens a window where you search and pick a saved scenario; the group
  gets its own copy, so editing it never changes the saved scenario, nor the reverse. In the catalogue, a
  saved scenario can be renamed, filed in a category, exported or deleted.

- **The Scenes page becomes the Catalogue**
  The page is renamed Catalogue and has two tabs: Scenes, as before, and Scenarios, for the saved
  scenarios.

- **A scene as a layer of another scene**
  A layer can now play a whole scene, chosen from the catalogue or from the local scenes of the group.
  The steps of the scene that contains it start, stop and fade it like any other layer, and choose which
  of its steps or contexts it plays. A new action, Change step or context, moves it to another step or
  context while it plays. In a contextual scene, each context says whether it plays, how loud, and on
  which of its steps or contexts. Since it is the same scene and not a copy, changes made to it apply
  everywhere it is used. DiceAudio does not let a scene play inside itself.

- **Loops in linear scenes**
  A new action, Go back to a step, takes the scene back to a step above, or to the same step, after the
  delay you choose. It can repeat a set number of times, after which the step carries on normally, or
  until you move on or stop the scene. The layers that are still playing when the scene comes back keep
  playing instead of starting over, so an ambience runs on without a break.

### Improvements

- **Clearer notifications**
  A notification now grows with its text instead of cutting it, stays in view under the title bar, has
  a button to close it, and stays open while the pointer is over it.

- **A warning before deleting a scene that another scene plays**
  If a scene is used as a layer elsewhere, DiceAudio names the scenes concerned and asks for
  confirmation, since those layers would then stay silent.

### Fixed

- **Notifications closing too early**
  When two notifications followed each other quickly, the second one could disappear almost at once.

### Please note

Once you use saved scenarios, scene layers or loops, the data files that contain them cannot be read by
an earlier version of DiceAudio. If you use DiceAudio on several computers with a shared data folder,
please update all of them to this version.
