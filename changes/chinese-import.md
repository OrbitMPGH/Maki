---
type: feature
section: Library
issue: 275
---
Importing a Chinese library works better:

- Titles match whether they are written in Simplified or Traditional Chinese, so 名偵探柯南 finds 名侦探柯南.
- A title that runs Chinese and Latin text together, like 死亡进化BIOMEGA, finds the series when MangaBaka lists the two parts as separate titles.
- File names like 第01卷, 第01话, 第十二话 and 全一册 are read as volumes and chapters without turning on a language under File name parsing.
- A folder with no metadata match can be imported under a title you type, with the summary, credits and genres from its ComicInfo.xml and a cover from the folder. Link it to MangaBaka later from the series page's menu.
