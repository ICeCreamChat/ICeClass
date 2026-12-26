"""Consume the synthetic NativeChecks frame in memory. No school or model connection."""
import json
from pathlib import Path
import sys


def main():
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'server'))
    from banban_math_reviews import MAX_BODY, decode_images, model_body

    raw = sys.stdin.buffer.read(MAX_BODY + 1)
    assert 0 < len(raw) <= MAX_BODY
    question, answer, _, _, process, speech, _, context = decode_images(raw)
    assert question is None and (answer.width, answer.height) == (320, 180)
    assert context.focus == (80, 45, 160, 90)
    assert (context.crop.width, context.crop.height) == (160, 90)
    assert len(context.comparisons) == 1 and context.detail is not None
    request = json.load(model_body({'model': 'offline-fixture', 'baseUrl': 'http://127.0.0.1'},
                                   question, answer, False, process, speech, context))
    parts = request['messages'][-1]['content']
    urls = [part['image_url']['url'] for part in parts if part['type'] == 'image_url']
    assert urls == [context.comparisons[0], answer.data_url(), context.crop.data_url(), context.detail]
    assert len(set(urls)) == 4
    print('Validated synthetic native images in memory: earlier crop, current page, focus, detail.')


if __name__ == '__main__':
    main()
