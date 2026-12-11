#!/usr/bin/env python3
"""Adds "Add as audiobook" to Telegram X's message-selection menu.

Selecting messages shows a 3-dot button; its menu offers "Add as one audiobook" and
"Add as separate audiobooks". Choosing one opens the Libation Mobile app with
vorath://telegram-add?chat=<id>&mode=one|separate&ids=<message ids>.
Usage: patch_telegram_x.py <path to Telegram-X checkout>
"""
import sys, pathlib

root = pathlib.Path(sys.argv[1])
mc = root / "app/src/main/java/org/thunderdog/challegram/ui/MessagesController.java"
ids = root / "app/src/main/res/values/ids.xml"


def replace_once(path, old, new):
    text = path.read_text(encoding="utf-8")
    if text.count(old) != 1:
        sys.exit(f"patch anchor not found exactly once in {path.name}: {old[:70]!r} ({text.count(old)})")
    path.write_text(text.replace(old, new, 1), encoding="utf-8")


replace_once(ids, "</resources>",
             '  <item type="id" name="menu_btn_vorath" />\n  <item type="id" name="btn_vorath_one" />\n'
             '  <item type="id" name="btn_vorath_separate" />\n</resources>')

replace_once(mc,
    "      HeaderButton reportButton = header.addButton(menu, R.id.menu_btn_report, R.drawable.baseline_report_24, iconColorId, this, Screen.dp(52f));\n",
    "      HeaderButton reportButton = header.addButton(menu, R.id.menu_btn_report, R.drawable.baseline_report_24, iconColorId, this, Screen.dp(52f));\n"
    "      header.addButton(menu, R.id.menu_btn_vorath, R.drawable.baseline_more_vert_24, iconColorId, this, Screen.dp(52f));\n")

replace_once(mc,
    "    } else if (id == R.id.menu_btn_copy) {\n      if (selectedMessageIds != null) {\n        copySelectedMessages();",
    "    } else if (id == R.id.menu_btn_vorath) {\n"
    "      if (selectedMessageIds != null && selectedMessageIds.size() > 0) {\n"
    "        showOptions(null, new int[] {R.id.btn_vorath_one, R.id.btn_vorath_separate},\n"
    "          new String[] {\"Add as one audiobook\", \"Add as separate audiobooks\"}, null,\n"
    "          new int[] {R.drawable.baseline_playlist_add_24, R.drawable.baseline_playlist_add_24}, (itemView, optionId) -> {\n"
    "            if (optionId == R.id.btn_vorath_one || optionId == R.id.btn_vorath_separate) {\n"
    "              sendSelectedToVorath(optionId == R.id.btn_vorath_one);\n"
    "            }\n"
    "            return true;\n"
    "          });\n"
    "      }\n"
    "    } else if (id == R.id.menu_btn_copy) {\n      if (selectedMessageIds != null) {\n        copySelectedMessages();")

replace_once(mc,
    "  private void copySelectedMessages () {\n",
    "  private void sendSelectedToVorath (boolean asOneBook) {\n"
    "    if (selectedMessageIds == null || selectedMessageIds.size() == 0) return;\n"
    "    StringBuilder b = new StringBuilder();\n"
    "    for (int i = 0; i < selectedMessageIds.size(); i++) {\n"
    "      if (i > 0) b.append(',');\n"
    "      b.append(selectedMessageIds.keyAt(i));\n"
    "    }\n"
    "    try {\n"
    "      Intent intent = new Intent(Intent.ACTION_VIEW, android.net.Uri.parse(\"vorath://telegram-add?chat=\" + getChatId()\n"
    "        + \"&mode=\" + (asOneBook ? \"one\" : \"separate\") + \"&ids=\" + b));\n"
    "      intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);\n"
    "      UI.getContext().startActivity(intent);\n"
    "      finishSelectMode(-1);\n"
    "    } catch (Throwable t) {\n"
    "      UI.showToast(\"Open the Libation Mobile app and update it to use this.\", android.widget.Toast.LENGTH_LONG);\n"
    "    }\n"
    "  }\n\n"
    "  private void copySelectedMessages () {\n")
print("patched")
