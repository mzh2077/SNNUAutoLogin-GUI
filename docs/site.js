(function () {
  "use strict";

  var header = document.querySelector(".site-header");
  var nav = document.getElementById("primary-nav");
  var navToggle = document.querySelector(".nav-toggle");

  function onScroll() {
    if (!header) return;
    header.classList.toggle("is-scrolled", window.scrollY > 8);
  }
  onScroll();
  window.addEventListener("scroll", onScroll, { passive: true });

  function closeNav() {
    if (!nav || !navToggle) return;
    nav.classList.remove("is-open");
    navToggle.setAttribute("aria-expanded", "false");
    navToggle.setAttribute("aria-label", "打开导航");
  }

  if (nav && navToggle) {
    navToggle.addEventListener("click", function () {
      var open = nav.classList.toggle("is-open");
      navToggle.setAttribute("aria-expanded", open ? "true" : "false");
      navToggle.setAttribute("aria-label", open ? "关闭导航" : "打开导航");
    });

    nav.addEventListener("click", function (event) {
      if (event.target.closest("a")) closeNav();
    });

    document.addEventListener("click", function (event) {
      if (!nav.classList.contains("is-open")) return;
      if (!nav.contains(event.target) && !navToggle.contains(event.target)) closeNav();
    });
  }

  /* ---------- Gallery ---------- */

  var tabs = Array.prototype.slice.call(document.querySelectorAll(".shot-tab"));
  var shotMain = document.getElementById("shot-main");
  var shotCaption = document.getElementById("shot-caption");
  var shotOpen = document.getElementById("shot-open");
  var current = 0;

  function showShot(index) {
    if (!tabs.length || !shotMain) return;
    current = (index + tabs.length) % tabs.length;
    var tab = tabs[current];
    var src = tab.getAttribute("data-src");
    var alt = tab.getAttribute("data-alt") || "";
    var caption = tab.getAttribute("data-caption") || "";

    shotMain.src = src;
    shotMain.alt = alt;
    if (src.indexOf("tray-menu") !== -1) {
      shotMain.setAttribute("width", "447");
      shotMain.setAttribute("height", "302");
    } else {
      shotMain.setAttribute("width", "884");
      shotMain.setAttribute("height", "1080");
    }
    if (shotCaption) shotCaption.textContent = caption;
    if (shotOpen) shotOpen.classList.toggle("is-wide", src.indexOf("tray-menu") !== -1);

    tabs.forEach(function (item, i) {
      var active = i === current;
      item.classList.toggle("is-active", active);
      item.setAttribute("aria-selected", active ? "true" : "false");
      item.tabIndex = active ? 0 : -1;
    });
  }

  tabs.forEach(function (tab, index) {
    tab.tabIndex = index === 0 ? 0 : -1;
    tab.addEventListener("click", function () {
      showShot(index);
    });
    tab.addEventListener("keydown", function (event) {
      if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
      event.preventDefault();
      var next = event.key === "ArrowRight" ? index + 1 : index - 1;
      var target = tabs[(next + tabs.length) % tabs.length];
      showShot(next);
      target.focus();
    });
  });

  /* ---------- Lightbox ---------- */

  var lightbox = document.getElementById("lightbox");
  var lightboxImg = document.getElementById("lightbox-img");
  var lightboxCaption = document.getElementById("lightbox-caption");
  var closeBtn = lightbox ? lightbox.querySelector(".lightbox-close") : null;
  var prevBtn = lightbox ? lightbox.querySelector(".lightbox-prev") : null;
  var nextBtn = lightbox ? lightbox.querySelector(".lightbox-next") : null;
  var lastFocus = null;

  function renderLightbox() {
    if (!lightbox || !tabs.length) return;
    var tab = tabs[current];
    lightboxImg.src = tab.getAttribute("data-src");
    lightboxImg.alt = tab.getAttribute("data-alt") || "";
    lightboxCaption.textContent = tab.getAttribute("data-caption") || "";
  }

  function openLightbox() {
    if (!lightbox) return;
    lastFocus = document.activeElement;
    renderLightbox();
    lightbox.hidden = false;
    document.body.style.overflow = "hidden";
    if (closeBtn) closeBtn.focus();
  }

  function closeLightbox() {
    if (!lightbox) return;
    lightbox.hidden = true;
    document.body.style.overflow = "";
    if (lastFocus && typeof lastFocus.focus === "function") lastFocus.focus();
  }

  function stepLightbox(delta) {
    showShot(current + delta);
    renderLightbox();
  }

  if (shotOpen) {
    shotOpen.addEventListener("click", openLightbox);
  }

  if (lightbox) {
    if (closeBtn) closeBtn.addEventListener("click", closeLightbox);
    if (prevBtn) prevBtn.addEventListener("click", function () { stepLightbox(-1); });
    if (nextBtn) nextBtn.addEventListener("click", function () { stepLightbox(1); });

    lightbox.addEventListener("click", function (event) {
      if (event.target === lightbox) closeLightbox();
    });

    document.addEventListener("keydown", function (event) {
      if (lightbox.hidden) return;
      if (event.key === "Escape") {
        closeLightbox();
      } else if (event.key === "ArrowLeft") {
        event.preventDefault();
        stepLightbox(-1);
      } else if (event.key === "ArrowRight") {
        event.preventDefault();
        stepLightbox(1);
      }
    });
  }

  /* ---------- FAQ accordion ---------- */

  var faqItems = Array.prototype.slice.call(document.querySelectorAll(".faq details"));
  faqItems.forEach(function (item) {
    item.addEventListener("toggle", function () {
      if (!item.open) return;
      faqItems.forEach(function (other) {
        if (other !== item) other.open = false;
      });
    });
  });
})();
