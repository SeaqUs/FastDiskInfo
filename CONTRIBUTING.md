# 贡献指南 / Contributing

欢迎提交 Issue 与 Pull Request。提问前建议先看 [README](README.md) 的第 7 节（常见问题）与第 8 节（已知限制），以及 [DESIGN.md](DESIGN.md) 里记的踩坑记录。

Issues and pull requests are welcome. Please read section 7 (FAQ) and section 8 (known limitations) of the [README](README.md) first, plus the pitfalls recorded in [DESIGN.md](DESIGN.md).

## 贡献许可 / Contribution licence

本项目以 **PolyForm Noncommercial License 1.0.0** 发布（见 [LICENSE](LICENSE)）。

**提交 Pull Request 即表示你同意**：你的贡献以本项目当前的 PolyForm Noncommercial License 1.0.0 授权发布，并且版权方可以在需要时**另行以其他许可（包括商业许可）分发**包含你贡献的代码。

This project is released under the **PolyForm Noncommercial License 1.0.0** (see [LICENSE](LICENSE)).

**By submitting a pull request you agree** that your contribution is licensed under this project's PolyForm Noncommercial License 1.0.0, and that the copyright holder may additionally distribute code containing your contribution under other licences, including commercial ones.

## 提交前请确认 / Before you submit

- 代码能通过 `build.ps1` 构建，且 `--selftest` 仍然全绿。
- 新增或修改的行为有对应验证（能区分红绿的用例，而不是只在绿的时候跑一遍）。
- 注释保持中英双语、无 emoji；不要提交与本次改动无关的重排或格式化。
- 不要提交本机路径、卷序列号、账号名等环境相关的真实值。

- `build.ps1` must build and `--selftest` must stay green.
- New or changed behaviour needs verification that can actually go red, not just a green run.
- Keep bilingual comments, no emoji, and no unrelated reformatting.
- Never commit real machine paths, volume serials or account names.
