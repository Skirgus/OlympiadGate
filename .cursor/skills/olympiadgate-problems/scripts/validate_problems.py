# -*- coding: utf-8 -*-
"""Check an OlympiadGate problem JSON before import.

Mirrors ImportParser plus the hint rule: a short answer must not appear in the hint.
"""
import json
import re
import sys
from pathlib import Path

TOKEN = re.compile(r"[0-9]+(?:\.[0-9]+)?|[a-zа-яё]+", re.IGNORECASE)
SHORT = re.compile(r"[0-9]+(?:\.[0-9]+)?|[a-zа-яё]+$", re.IGNORECASE)


def collapse(value):
    if value is None:
        return ""
    text = str(value).strip()
    if not text:
        return ""
    return re.sub(r"\s+", " ", text)


def normalize(value):
    return collapse(value).replace(",", ".").lower()


def tokens(value):
    return TOKEN.findall(normalize(value))


def hint_leaks(hint, answer):
    left = normalize(hint)
    right = normalize(answer)
    if not right or not left:
        return False
    if left == right:
        return True
    if SHORT.fullmatch(right):
        return right in tokens(hint)
    return right in left


LEVEL_WORDS = {
    "0": 0,
    "1": 1,
    "2": 2,
    "3": 3,
    "лёгкий": 1,
    "легкий": 1,
    "лёгкая": 1,
    "легкая": 1,
    "средний": 2,
    "средняя": 2,
    "сложный": 3,
    "сложная": 3,
    "тяжёлый": 3,
    "тяжелый": 3,
    "тяжёлая": 3,
    "тяжелая": 3,
}


def read_level(value):
    if isinstance(value, bool) or value is None:
        return None
    if isinstance(value, int):
        return value if value in (0, 1, 2, 3) else None
    if isinstance(value, float) and value == int(value):
        return int(value) if int(value) in (0, 1, 2, 3) else None
    if isinstance(value, str):
        return LEVEL_WORDS.get(value.strip().lower())
    return None


def read_grade(value):
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value
    if isinstance(value, float) and value == int(value):
        return int(value)
    if isinstance(value, str):
        text = value.strip()
        if re.fullmatch(r"-?\d+", text):
            return int(text)
    return None


def prop(obj, *names):
    wanted = {name.lower() for name in names}
    for key, value in obj.items():
        if key.lower() in wanted:
            return value
    return None


def text_of(obj, *names):
    value = prop(obj, *names)
    if isinstance(value, str) and value.strip():
        return value.strip()
    return ""


def answers_of(obj):
    value = prop(obj, "answers", "answer")
    if value is None:
        return []
    parts = value if isinstance(value, list) else [value]
    found = []
    for part in parts:
        if isinstance(part, bool):
            continue
        if isinstance(part, (int, float)):
            raw = str(part) if not isinstance(part, float) else json.dumps(part)
            text = raw.strip()
        elif isinstance(part, str):
            text = part.strip()
        else:
            continue
        if text:
            found.append(text)
    return found


def validate(document):
    errors = []
    if isinstance(document, list):
        problems = document
        file_direction = ""
        file_grade = None
        file_olympiad = ""
    elif isinstance(document, dict):
        problems = prop(document, "problems")
        if not isinstance(problems, list):
            return ["В файле нет списка problems."]
        file_direction = collapse(text_of(document, "direction"))
        file_olympiad = collapse(text_of(document, "olympiad"))
        grade_value = prop(document, "grade")
        file_grade = read_grade(grade_value) if grade_value is not None else None
    else:
        return ["JSON должен быть объектом со списком problems."]

    seen = set()
    for index, item in enumerate(problems, 1):
        where = f"Задача {index}"
        if not isinstance(item, dict):
            errors.append(f"{where}: строка должна быть объектом.")
            continue

        statement = text_of(item, "statement", "text", "problem")
        answers = answers_of(item)
        direction = collapse(text_of(item, "direction")) or file_direction
        olympiad = collapse(text_of(item, "olympiad")) or file_olympiad
        hint = text_of(item, "hint")
        solution = text_of(item, "solution", "solutionComment")
        note = text_of(item, "note") or statement[:40]
        level_value = prop(item, "level", "difficulty")
        if level_value is not None and read_level(level_value) is None:
            errors.append(f"{where} ({note}): уровень должен быть 1, 2 или 3.")

        own_grade = prop(item, "grade")
        if own_grade is not None:
            grade = read_grade(own_grade)
            grade_missing = grade is None
        else:
            grade = file_grade
            grade_missing = file_grade is None

        if not statement:
            errors.append(f"{where} ({note}): пустое условие.")
        if not answers:
            errors.append(f"{where} ({note}): нет ни одного ответа.")
        if not direction:
            errors.append(f"{where} ({note}): не указано направление.")
        if grade_missing or grade is None or grade < 1 or grade > 11:
            errors.append(f"{where} ({note}): класс должен быть от 1 до 11.")
        if not hint:
            errors.append(f"{where} ({note}): нет подсказки.")
        if not solution:
            errors.append(f"{where} ({note}): нет решения для администратора.")
        for answer in answers:
            if hint and hint_leaks(hint, answer):
                errors.append(f"{where} ({note}): подсказка содержит ответ «{answer}».")
                break

        if statement and direction and grade is not None:
            key = (normalize(direction), grade, normalize(olympiad), normalize(statement))
            if key in seen:
                errors.append(f"{where} ({note}): повтор условия в этом файле.")
            seen.add(key)

    return errors


def self_test():
    good = {
        "direction": "Математика",
        "grade": 4,
        "problems": [
            {
                "statement": "Сколько будет два плюс два?",
                "answers": ["4", "четыре"],
                "hint": "Сложи одинаковые слагаемые.",
                "solution": "2 + 2 = 4.",
            }
        ],
    }
    leaked = {
        "direction": "Математика",
        "grade": 4,
        "problems": [
            {
                "statement": "Пример",
                "answers": ["4"],
                "hint": "4",
                "solution": "Четыре.",
            }
        ],
    }
    numbered = {
        "direction": "Математика",
        "grade": 4,
        "problems": [
            {
                "statement": "Последняя цифра",
                "answers": ["4", "четыре"],
                "hint": "Смотри круг 2, 4, 8, 6.",
                "solution": "Цифра 4.",
            }
        ],
    }
    assert validate(good) == []
    assert any("ответ" in error for error in validate(leaked))
    assert any("ответ" in error for error in validate(numbered))
    assert validate({"grade": 4}) == ["В файле нет списка problems."]


def main():
    if len(sys.argv) == 2 and sys.argv[1] == "--self-test":
        self_test()
        print("OK self-test")
        return 0
    if len(sys.argv) != 2:
        print("Использование: python validate_problems.py <file.json>", file=sys.stderr)
        return 2

    path = Path(sys.argv[1])
    try:
        document = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        print(f"Файл не найден: {path}", file=sys.stderr)
        return 2
    except json.JSONDecodeError as error:
        print(f"Файл не является JSON: {error}", file=sys.stderr)
        return 1

    errors = validate(document)
    if errors:
        print("\n".join(errors))
        return 1

    count = len(document["problems"]) if isinstance(document, dict) else len(document)
    print(f"OK {count}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
