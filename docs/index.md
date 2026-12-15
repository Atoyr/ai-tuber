# AITuber ドキュメント

Claude API を頭脳とする AITuber(AIバーチャル配信者)のドキュメントです。
リポジトリは [Atoyr/ai-tuber](https://github.com/Atoyr/ai-tuber)。

## 使い方マニュアル

- **[利用者向け運用マニュアル](manual.md)** — セットアップから各モードの実行方法・トラブルシューティングまで
- [Studio(配信コントロールパネル)の使い方](studio-usage.md)
- **[ポトフ Live2D 表示・表情操作マニュアル](potofu-live2d-manual.md)** — Live2D の起動・ブラウザ操作パネル・9種類の表情プリセット・OBS 設定まで

## 設計ドキュメント

- [全体アーキテクチャと動作仕様](architecture.md)
- [Studio(配信コントロールパネル)の設計](studio-architecture.md)
- [ペルソナ外部化(人格の別リポジトリ管理)の設計](persona-architecture.md)
- [ブログ自動投稿の設計](blog-architecture.md)
- [配信 E2E テストと画面表示の AI 検証(StageCheck)の設計](e2e-test-architecture.md)
- [第1〜5段階 監査後の継続実装 (トークン使用量・実況観測・記憶の類似判定・StageCheck)](stages1-5-continuation.md)
- [TwitterBot の Linux 常時運用](twitterbot-linux-deployment.md)

- [配信の評価記録と振り返り(第5段階)](evaluation.md)
- [記憶の運用(第4段階)](memory-operations.md)
- [記憶 DB の暗号化(任意)](memory-encryption.md)
- [LLM の推定料金と上限アラート(任意)](llm-budget.md)
- [実機検証の準備](device-validation.md)
- [第1〜5段階の追加監査と検証証跡](stages1-5-audit.md)

## 進捗

- **[実装状況(実装済み・計画中・実機未検証)](status.md)** — 現在の状態はこちらと TODO.md を正とする
- [実装計画とタスク](implementation-plan.md)
