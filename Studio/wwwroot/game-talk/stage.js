"use strict";

// イベント購読・アバター・表示時間は通常の配信画面と共通の overlay.js に任せる。
(() => {
  const params = new URLSearchParams(location.search);
  if (params.get("farm") === "1") {
    const game = document.createElement("iframe");
    game.title = "秋の収穫祭";
    game.src = "/farm/?obs=1";
    document.querySelector(".gameframe").append(game);
    if (!params.has("topic")) params.set("topic", "のんびり牧場づくり / 秋の収穫祭");
    if (!params.has("question")) params.set("question", "かぼちゃなら、\nスープ派？ プリン派？");
  }
  document.getElementById("topic").textContent = params.get("topic") || "ゲームと雑談";
  document.getElementById("question").textContent = params.get("question") || "今、どんなゲームに\nハマってる？";

  const clock = document.getElementById("clock");
  const time = new Intl.DateTimeFormat("ja-JP", {
    hour: "2-digit", minute: "2-digit", hourCycle: "h23", timeZone: "Asia/Tokyo",
  });
  function tick() {
    clock.textContent = time.format(new Date());
  }
  tick();
  setInterval(tick, 1000);

  // ゲーム画面に字幕を重ねない。長文は最大3行に収め、さらに長い場合は CSS で省略する。
  const caption = document.getElementById("subtitle-text");
  function fitCaption() {
    for (const size of [43, 40, 36, 32, 27]) {
      caption.style.setProperty("--size", size + "px");
      if (caption.offsetHeight <= 104) break;
    }
  }
  new MutationObserver(fitCaption).observe(caption, { childList: true });
})();
