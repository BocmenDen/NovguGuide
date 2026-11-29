#!/bin/sh
# snap.sh <dir>: сохранить текущий код конвейера в deliverables/night/<dir>/code
cd D:/GitHub/NovguGuide && D=deliverables/night/$1/code && mkdir -p $D && cp -r src/NovguGuide.Guide/Services/Story src/NovguGuide.StoryLab/Program.cs tools/story_viewer.py tools/story_viewer.html docs/research/judge/JUDGE-PROMPT.md $D/ && echo saved $D
