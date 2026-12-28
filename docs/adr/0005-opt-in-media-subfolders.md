# Subfolder scanning for Photos and Videos

Photos and Videos can scan up to eight levels below the selected folder when
Include subfolders is enabled, which is the default since 0.1.8-rc.2. The 20,000-entry limit covers the entire scan.
Traversal supports camera import trees while preserving the original one-folder
scope of Organize. Turning the option off limits a media scan to one folder.

Traversal leaves linked, hidden, system, online-only, and protected directories
alone. It also skips the destination subtree when the destination is inside the
source, and existing date, Screenshots, and Duplicates folders directly inside
the destination. The preview shows where each nested file came from.

Apply still requires reviewed file identities and exact destination paths. A
nested source must stay inside the same root and depth limit. The core guards
its ancestors while inspecting and moving the file. Original directories stay
in place so the existing journal can restore files to their original paths.
