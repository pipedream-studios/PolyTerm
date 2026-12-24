# Tab groups

Tabs that belong together, such as every production server, can be put in a group with a name and a
colour. Any kind of tab can be in one, and a tab is in one group or none.

A group's tabs sit next to each other, with a line in the group's colour under them and its name in
front of the first one. If the tabs wrap onto another row, the line carries on there. A tab's own colour
still tints its title. Screen readers get the group with the tab's name: "web-1, group prod".

## Using groups

Right-click a **tab**:

- **Add to Group:** pick a group, or **New Group…** to name one. The tab moves next to the group's other
  tabs. Typing the name of a group that exists already adds the tab to that one; capitals don't matter.
- **Remove from Group:** shown while the tab is in a group.

Right-click the **group's name**:

- **Rename Group…**, which double-clicking the name also does. Giving it another group's name joins the two.
- **Group Colour:** one of the tab colours. A new group starts with one that no other group uses, while
  there is one.
- **Ungroup:** the tabs stay open, and the group goes.
- **Close All Tabs:** closes them one by one, each by its connection's **On Close** setting. Cancelling
  one of the questions leaves the rest open.

## What happens to a tab's group

| When | The group |
| --- | --- |
| A new tab opens | None, at the end of the strip |
| An ended tab is reconnected | Kept |
| A session is detached, then reattached | Kept. If it was ungrouped meanwhile, it is made again |
| Its last tab closes | Leaves the strip, but stays in **Add to Group** with its colour |
| PolyTerm quits | Forgotten |

## In the code

`TabGroups` (`Views/ViewModels/TabGroups.cs`, `MainViewModel.Groups`) owns the groups and decides where
grouped tabs go. Add tabs with its `Add`, not `Tabs.Add`, and don't move the active tab with `Tabs.Move`:
the `TabControl` drops its selection. `MembersChanged` and `Closed` tell of changes once they are complete.
