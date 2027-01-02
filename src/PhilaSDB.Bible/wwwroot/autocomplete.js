(function () {
  var books = window.__BIBLE_BOOKS__;
  if (!books) return;

  var input = document.getElementById("q");
  var list = document.getElementById("autocomplete-list");
  if (!input || !list) return;

  var activeIdx = -1;

  function getSegments(val) {
    var i = val.lastIndexOf(";");
    if (i === -1) return { before: "", active: val };
    return { before: val.substring(0, i + 1), active: val.substring(i + 1) };
  }

  function hasChapterDigit(seg) {
    // Hide dropdown when user has typed a letter followed by a space then digit
    // e.g. "John 3" or "Gen 1" — but allow "1 J" (numbered book prefix)
    return /[a-z]\s+\d/i.test(seg);
  }

  function getMatches(query) {
    var q = query.trim().toLowerCase();
    if (!q) return [];
    var seen = {};
    var results = [];
    for (var i = 0; i < books.length; i++) {
      var b = books[i];
      var aliases = b.aliases;
      for (var j = 0; j < aliases.length; j++) {
        if (aliases[j].indexOf(q) === 0) {
          if (!seen[b.name]) {
            seen[b.name] = true;
            results.push(b.name);
          }
          break;
        }
      }
    }
    return results;
  }

  function render(matches) {
    list.innerHTML = "";
    activeIdx = -1;
    if (matches.length === 0) {
      list.style.display = "none";
      return;
    }
    for (var i = 0; i < matches.length; i++) {
      var div = document.createElement("div");
      div.className = "autocomplete-item";
      div.textContent = matches[i];
      div.setAttribute("data-name", matches[i]);
      div.addEventListener("mousedown", onItemMousedown);
      list.appendChild(div);
    }
    list.style.display = "block";
  }

  function hideList() {
    list.style.display = "none";
    activeIdx = -1;
  }

  function select(name) {
    var seg = getSegments(input.value);
    input.value = seg.before + name + " ";
    input.dispatchEvent(new Event('input', { bubbles: true }));
    hideList();
    input.focus();
  }

  function onItemMousedown(e) {
    e.preventDefault();
    select(e.currentTarget.getAttribute("data-name"));
  }

  function setActive(items) {
    for (var i = 0; i < items.length; i++) {
      items[i].classList.remove("active");
    }
    if (activeIdx >= 0 && activeIdx < items.length) {
      items[activeIdx].classList.add("active");
      items[activeIdx].scrollIntoView({ block: "nearest" });
    }
  }

  input.addEventListener("input", function () {
    var seg = getSegments(input.value);
    var active = seg.active;
    if (hasChapterDigit(active)) {
      hideList();
      return;
    }
    var matches = getMatches(active);
    render(matches);
  });

  input.addEventListener("keydown", function (e) {
    var items = list.querySelectorAll(".autocomplete-item");
    if (!items.length || list.style.display === "none") return;

    if (e.key === "ArrowDown") {
      e.preventDefault();
      activeIdx = (activeIdx + 1) % items.length;
      setActive(items);
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      activeIdx = (activeIdx - 1 + items.length) % items.length;
      setActive(items);
    } else if (e.key === "Enter" && activeIdx >= 0) {
      e.preventDefault();
      select(items[activeIdx].getAttribute("data-name"));
    } else if (e.key === "Escape") {
      hideList();
    }
  });

  input.addEventListener("blur", function () {
    setTimeout(hideList, 150);
  });

  document.addEventListener("click", function (e) {
    if (!list.contains(e.target) && e.target !== input) {
      hideList();
    }
  });
})();
