/*
 * MyDesktop 官网脚本：顶栏、页脚、版本信息、更新日志、致谢、演示视频按需播放。
 * 全部是原生 JS，不依赖任何库。
 * 更新日志、致谢、最新版本信息由 Build-Site.ps1 在组装网站时放进 data/ 目录，这里只读同一个网站里的文件，不访问 GitHub。
 */
"use strict";

/*
 * 站点配置：有了国内下载、商店页面的链接后填在这里，对应的按钮会自动出现；留空时不显示。
 */
const SITE = {
	repo: "https://github.com/mizepeng/my-desktop",
	bilibili: "https://space.bilibili.com/40760541",
	// 首页「看完整介绍视频」的链接：B 站上的 MyDesktop 介绍视频
	introVideo: "https://www.bilibili.com/video/BV1SppP6pEUB/",
	// 国内下载地址（网盘或镜像）
	domesticDownload: "",
	// 赞助版的微软商店页面
	msStore: "",
	// 赞助版的 Steam 商店页面
	steam: "",
};

const ROOT = document.body.dataset.root || "./";

const ICONS = {
	github: '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.01 8.01 0 0 0 16 8c0-4.42-3.58-8-8-8z"/></svg>',
	bilibili: '<svg viewBox="0 0 24 24" aria-hidden="true"><path fill-rule="evenodd" d="M6.9 2.3a1 1 0 0 1 1.4 0L10.8 4.8h2.4l2.5-2.5a1 1 0 1 1 1.4 1.4l-1.1 1.1H19a3 3 0 0 1 3 3v9.4a3 3 0 0 1-3 3H5a3 3 0 0 1-3-3V7.8a3 3 0 0 1 3-3h3l-1.1-1.1a1 1 0 0 1 0-1.4zM5 6.8a1 1 0 0 0-1 1v9.4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1V7.8a1 1 0 0 0-1-1H5zm2.6 4.3a1 1 0 0 1 1.2-.7l2 .6a1 1 0 0 1-.6 1.9l-2-.6a1 1 0 0 1-.6-1.2zm8.8 0a1 1 0 0 0-1.2-.7l-2 .6a1 1 0 0 0 .6 1.9l2-.6a1 1 0 0 0 .6-1.2zM9 14.6c.6.6 1.6 1 3 1s2.4-.4 3-1"/></svg>',
	menu: '<svg viewBox="0 0 24 24" fill="none" stroke-width="2" stroke-linecap="round" aria-hidden="true"><path d="M4 7h16M4 12h16M4 17h16"/></svg>',
};

function escapeHtml(text) {
	return text.replace(/[&<>"']/g, ch => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[ch]);
}

/*
 * 行内 Markdown：只处理仓库文档里用到的几种写法（加粗、行内代码、链接），先转义再替换，不会把文档内容当作 HTML 执行。
 */
function inlineMarkdown(text) {
	let html = escapeHtml(text);
	html = html.replace(/`([^`]+)`/g, "<code>$1</code>");
	html = html.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
	html = html.replace(/\[([^\]]+)\]\((https?:\/\/[^)\s]+)\)/g, '<a href="$2">$1</a>');
	return html;
}

async function fetchData(name) {
	const response = await fetch(ROOT + "data/" + name, { cache: "no-cache" });
	if (!response.ok) {
		throw new Error(`读取 data/${name} 失败：HTTP ${response.status}`);
	}
	return response;
}

function showLoadError(container, what, err) {
	console.error(err);
	container.innerHTML = `<div class="load-error">${escapeHtml(what)}加载失败（${escapeHtml(err.message)}），可以到 <a href="${SITE.repo}">GitHub</a> 查看。</div>`;
}

/* ---------- 顶栏与页脚 ---------- */

function renderHeader() {
	const header = document.querySelector(".site-header");
	if (!header) {
		return;
	}
	const page = document.body.dataset.page || "home";
	const current = name => (name === page ? ' aria-current="page"' : "");
	header.innerHTML = `
		<div class="wrap">
			<a class="brand" href="${ROOT}"><img src="${ROOT}assets/img/app.png" alt="" width="30" height="30"><span>MyDesktop</span><small>桌面分区</small></a>
			<button class="nav-toggle" type="button" aria-label="打开菜单" aria-expanded="false">${ICONS.menu}</button>
			<nav class="nav" aria-label="主菜单">
				<a href="${ROOT}#features">功能</a>
				<a href="${ROOT}#download">下载</a>
				<a href="${ROOT}changelog/"${current("changelog")}>更新日志</a>
				<a href="${ROOT}faq/"${current("faq")}>常见问题</a>
				<a href="${ROOT}thanks/"${current("thanks")}>致谢</a>
				<span class="icon-row">
					<a class="icon-link" href="${SITE.bilibili}" title="B 站：麦格马戈登" aria-label="B 站">${ICONS.bilibili}</a>
					<a class="icon-link" href="${SITE.repo}" title="GitHub" aria-label="GitHub">${ICONS.github}</a>
				</span>
			</nav>
		</div>`;
	const toggle = header.querySelector(".nav-toggle");
	const nav = header.querySelector(".nav");
	toggle.addEventListener("click", () => {
		const open = nav.classList.toggle("open");
		toggle.setAttribute("aria-expanded", String(open));
	});
	nav.addEventListener("click", event => {
		if (event.target.closest("a")) {
			nav.classList.remove("open");
			toggle.setAttribute("aria-expanded", "false");
		}
	});
}

function renderFooter() {
	const footer = document.querySelector(".site-footer");
	if (!footer) {
		return;
	}
	const year = new Date().getFullYear();
	footer.innerHTML = `
		<div class="wrap">
			<div class="footer-grid">
				<div>
					<a class="brand" href="${ROOT}"><img src="${ROOT}assets/img/app.png" alt="" width="30" height="30"><span>MyDesktop</span><small>桌面分区</small></a>
					<p style="margin:12px 0 0;max-width:340px">让 Windows 11 桌面井井有条。</p>
				</div>
				<div class="footer-links">
					<div>
						<h4>产品</h4>
						<a href="${ROOT}#features">功能</a>
						<a href="${ROOT}#download">下载</a>
						<a href="${ROOT}changelog/">更新日志</a>
					</div>
					<div>
						<h4>帮助</h4>
						<a href="${ROOT}faq/">常见问题</a>
						<a href="${SITE.repo}/issues/new/choose">反馈问题</a>
						<a href="${ROOT}privacy/">隐私说明</a>
					</div>
					<div>
						<h4>关注</h4>
						<a href="${SITE.bilibili}">B 站：麦格马戈登</a>
						<a href="${SITE.repo}">GitHub</a>
						<a href="${ROOT}thanks/">致谢</a>
					</div>
				</div>
			</div>
			<p class="footer-note">© ${year} MyDesktop。源代码公开只为方便查看，不是开源项目，未经许可不得复制、修改或再分发。<br>页面中的演示画面基于项目的界面演示素材制作，文件名与布局均为示例。</p>
		</div>`;
}

/* ---------- 最新版本 ---------- */

function formatDate(iso) {
	// 按北京时间取日期，和更新日志里的日期一致
	return new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Shanghai", year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date(iso));
}

function formatSize(bytes) {
	return (bytes / 1024 / 1024).toFixed(1) + " MB";
}

let releasePromise = null;

function loadRelease() {
	if (!releasePromise) {
		releasePromise = fetchData("release.json").then(r => r.json());
	}
	return releasePromise;
}

async function applyRelease() {
	const targets = document.querySelectorAll("[data-rel]");
	if (targets.length === 0) {
		return;
	}
	let release;
	try {
		release = await loadRelease();
	}
	catch (err) {
		console.error(err);
		// 下载按钮的默认地址是 GitHub 发行版页面，读不到版本信息时照样能下载；这里只把出错写在版本信息的位置上
		document.querySelectorAll("[data-rel-error]").forEach(el => {
			el.hidden = false;
			el.textContent = "版本信息加载失败，点下载会打开 GitHub 发行版页面。";
		});
		return;
	}
	const values = {
		version: "v" + release.version,
		date: formatDate(release.publishedAt),
		size: formatSize(release.installer.size),
		sha256: release.installer.sha256,
		name: release.installer.name,
	};
	targets.forEach(el => {
		const key = el.dataset.rel;
		if (key === "download") {
			el.href = release.installer.url;
		}
		else if (key === "notes") {
			el.href = release.url;
		}
		else if (key in values) {
			el.textContent = values[key];
		}
		else {
			throw new Error(`未知的 data-rel：${key}`);
		}
	});
	document.querySelectorAll("[data-rel-ready]").forEach(el => {
		el.hidden = false;
	});
}

function applyConfigLinks() {
	const links = {
		domestic: SITE.domesticDownload,
		msstore: SITE.msStore,
		steam: SITE.steam,
		intro: SITE.introVideo,
	};
	document.querySelectorAll("[data-cfg]").forEach(el => {
		const url = links[el.dataset.cfg];
		if (url === undefined) {
			throw new Error(`未知的 data-cfg：${el.dataset.cfg}`);
		}
		if (url) {
			el.href = url;
			el.hidden = false;
		}
	});
	// 商店链接填上之后，占位框换成可以点的按钮
	document.querySelectorAll("[data-store]").forEach(slot => {
		const url = links[slot.dataset.store];
		if (!url) {
			return;
		}
		const link = document.createElement("a");
		link.className = slot.className;
		link.href = url;
		link.innerHTML = slot.innerHTML;
		link.querySelector("small").textContent = "前往商店";
		slot.replaceWith(link);
	});
}

/* ---------- 更新日志 ---------- */

function compareVersion(a, b) {
	const pa = a.split(".").map(Number);
	const pb = b.split(".").map(Number);
	for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
		const diff = (pa[i] || 0) - (pb[i] || 0);
		if (diff !== 0) {
			return diff;
		}
	}
	return 0;
}

const KINDS = {
	"新增": "add",
	"改进": "improve",
	"修复": "fix",
};

/*
 * 解析 docs/CHANGELOG.md：「## 版本（日期）」开始一个版本，「- 新增：…」这样的行是一条改动，其余文字作为说明段落。
 * 认不出的标题格式直接报错，免得哪天改了格式、网站悄悄少了版本。
 */
function parseChangelog(markdown) {
	const releases = [];
	let current = null;
	for (const raw of markdown.split("\n")) {
		const line = raw.trimEnd();
		if (line === "" || line.startsWith("# ")) {
			continue;
		}
		if (line.startsWith("## ")) {
			const match = line.match(/^## (\d+\.\d+\.\d+)（(\d{4}-\d{2}-\d{2})）$/);
			if (!match) {
				throw new Error(`更新日志里认不出的版本标题：${line}`);
			}
			current = { version: match[1], date: match[2], notes: [], items: [] };
			releases.push(current);
			continue;
		}
		if (!current) {
			throw new Error(`更新日志在第一个版本标题之前有内容：${line}`);
		}
		if (line.startsWith("- ")) {
			const body = line.slice(2);
			const kindMatch = body.match(/^(新增|改进|修复)：(.*)$/);
			if (kindMatch) {
				current.items.push({ kind: KINDS[kindMatch[1]], label: kindMatch[1], text: kindMatch[2] });
			}
			else {
				current.items.push({ kind: "other", label: "", text: body });
			}
			continue;
		}
		current.notes.push(line);
	}
	return releases;
}

function renderRelease(release, isLatest) {
	const items = release.items.map(item => {
		const label = item.label ? `<span class="kind kind-${item.kind}">${item.label}</span>` : '<span class="kind kind-other">·</span>';
		return `<li data-kind="${item.kind}">${label}<span>${inlineMarkdown(item.text)}</span></li>`;
	}).join("");
	const notes = release.notes.map(n => `<p style="margin:0 0 12px;color:var(--text-2)">${inlineMarkdown(n)}</p>`).join("");
	return `
		<article class="release" id="v${release.version}">
			<div class="release-head">
				<h2>${release.version}</h2>
				<time datetime="${release.date}">${release.date}</time>
				${isLatest ? '<span class="badge badge-free">最新版本</span>' : ""}
			</div>
			<div>${notes}<ul class="changes">${items}</ul></div>
		</article>`;
}

async function loadReleasedChangelog() {
	const [markdown, release] = await Promise.all([
		fetchData("CHANGELOG.md").then(r => r.text()),
		loadRelease(),
	]);
	// 只显示已经发了 Release 的版本：发版时先提交更新日志、几分钟后才建 Release，这段时间里不显示下载不到的新版本
	return parseChangelog(markdown).filter(r => compareVersion(r.version, release.version) <= 0);
}

async function initChangelogPage() {
	const container = document.getElementById("changelog");
	if (!container) {
		return;
	}
	let releases;
	try {
		releases = await loadReleasedChangelog();
	}
	catch (err) {
		showLoadError(container, "更新日志", err);
		return;
	}
	const counts = { add: 0, improve: 0, fix: 0 };
	releases.forEach(r => r.items.forEach(i => {
		if (i.kind in counts) {
			counts[i.kind]++;
		}
	}));
	container.innerHTML = `
		<div class="filters" role="group" aria-label="按类型筛选">
			<button class="chip" type="button" data-filter="all" aria-pressed="true">全部 · ${releases.length} 个版本</button>
			<button class="chip" type="button" data-filter="add" aria-pressed="false">新增 ${counts.add}</button>
			<button class="chip" type="button" data-filter="improve" aria-pressed="false">改进 ${counts.improve}</button>
			<button class="chip" type="button" data-filter="fix" aria-pressed="false">修复 ${counts.fix}</button>
		</div>
		${releases.map((r, i) => renderRelease(r, i === 0)).join("")}`;
	openExternalInNewTab(container);
	container.querySelectorAll(".chip").forEach(chip => {
		chip.addEventListener("click", () => {
			const filter = chip.dataset.filter;
			container.querySelectorAll(".chip").forEach(c => c.setAttribute("aria-pressed", String(c === chip)));
			container.querySelectorAll(".release").forEach(article => {
				let visible = 0;
				article.querySelectorAll(".changes li").forEach(li => {
					const show = filter === "all" || li.dataset.kind === filter;
					li.hidden = !show;
					visible += show ? 1 : 0;
				});
				article.hidden = visible === 0;
			});
		});
	});
	if (location.hash) {
		document.getElementById(location.hash.slice(1))?.scrollIntoView();
	}
}

async function initLatestChanges() {
	const container = document.getElementById("latest-changes");
	if (!container) {
		return;
	}
	let latest;
	try {
		latest = (await loadReleasedChangelog())[0];
	}
	catch (err) {
		showLoadError(container, "最近更新", err);
		return;
	}
	container.innerHTML = renderRelease(latest, true).replace('class="release"', 'class="release" style="border-top:none;padding:0;grid-template-columns:1fr"');
	openExternalInNewTab(container);
}

/* ---------- 致谢 ---------- */

/*
 * 解析 docs/THANKS.md：第一段是开场白，表格每一行是一位用户（昵称、来自、简述、帮了什么、版本）。
 */
function parseThanks(markdown) {
	const lines = markdown.split("\n").map(l => l.trim());
	const intro = lines.find(l => l !== "" && !l.startsWith("#") && !l.startsWith("|"));
	const rows = lines.filter(l => l.startsWith("|")).map(l => l.slice(1, -1).split("|").map(c => c.trim()));
	if (rows.length < 2 || rows[0][0] !== "昵称") {
		throw new Error("致谢名单的表格格式变了，表头第一列应是「昵称」");
	}
	const people = rows.slice(2).map(cells => {
		if (cells.length !== 5) {
			throw new Error(`致谢名单里列数不对的一行：${cells.join(" | ")}`);
		}
		const [name, from, brief, detail, versions] = cells;
		return {
			name,
			from,
			brief,
			detail,
			versions: versions === "—" ? [] : versions.split("、"),
		};
	});
	return { intro, people };
}

function avatarColor(name) {
	let hash = 0;
	for (const ch of name) {
		hash = (hash * 31 + ch.codePointAt(0)) >>> 0;
	}
	const hue = hash % 360;
	return `linear-gradient(135deg, hsl(${hue} 70% 58%), hsl(${(hue + 50) % 360} 70% 48%))`;
}

function linkIssues(html) {
	// 跳过转义出来的 &#39; 这类字符实体
	return html.replace(/(?<!&)#(\d+)/g, `<a href="${SITE.repo}/issues/$1">#$1</a>`);
}

async function initThanksPage() {
	const container = document.getElementById("thanks");
	if (!container) {
		return;
	}
	let data;
	try {
		data = parseThanks(await fetchData("THANKS.md").then(r => r.text()));
	}
	catch (err) {
		showLoadError(container, "致谢名单", err);
		return;
	}
	const fromGitHub = data.people.filter(p => p.from.includes("GitHub")).length;
	const fromBili = data.people.filter(p => p.from.includes("B 站")).length;
	const shipped = data.people.filter(p => p.versions.length > 0).length;
	document.getElementById("thanks-intro").innerHTML = inlineMarkdown(data.intro);
	container.innerHTML = `
		<div class="thanks-stats">
			<div class="stat"><b>${data.people.length}</b><span>位用户</span></div>
			<div class="stat"><b>${fromBili}</b><span>来自 B 站</span></div>
			<div class="stat"><b>${fromGitHub}</b><span>来自 GitHub</span></div>
			<div class="stat"><b>${shipped}</b><span>位的反馈已变成改进</span></div>
		</div>
		<div class="people">
			${data.people.map(p => `
				<article class="person">
					<div class="person-top">
						<span class="avatar" style="background:${avatarColor(p.name)}" aria-hidden="true">${escapeHtml(Array.from(p.name)[0].toUpperCase())}</span>
						<div>
							<h3>${escapeHtml(p.name)}</h3>
							<span class="from">${escapeHtml(p.from)}</span>
						</div>
					</div>
					<p>${inlineMarkdown(p.brief)}</p>
					<details>
						<summary>帮了什么</summary>
						<p>${linkIssues(inlineMarkdown(p.detail))}</p>
					</details>
					<div class="versions">${p.versions.map(v => `<span>${escapeHtml(v)}</span>`).join("")}</div>
				</article>`).join("")}
		</div>`;
	openExternalInNewTab(container);
}

/* ---------- 站外链接 ---------- */

/*
 * 站外链接（B 站、GitHub 等）在新标签页打开。
 * 下载安装包的按钮除外，免得多开一个一闪而过的空白标签页。
 */
function openExternalInNewTab(scope) {
	scope.querySelectorAll("a[href]").forEach(a => {
		if (a.hostname === location.hostname || a.dataset.rel === "download") {
			return;
		}
		a.target = "_blank";
		a.rel = "noopener";
	});
}

/* ---------- 演示视频与动效 ---------- */

const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)").matches;

/*
 * 常见问题展开、收起的动画：<details> 本身切换时没有过渡，这里用 Web Animations 补一段高度变化，展开时内容淡入。
 * 收起时等动画播完才真正关上；动画中途再点会从当前高度直接反向。
 */
function initFaqAnimation() {
	document.querySelectorAll("details.faq").forEach(details => {
		const summary = details.querySelector("summary");
		const answer = details.querySelector(".answer");
		let animation = null;
		// 箭头跟着 is-open 转，点下去立刻转，不用等收起动画播完
		details.classList.toggle("is-open", details.open);
		details.addEventListener("toggle", () => details.classList.toggle("is-open", details.open));
		if (reduceMotion) {
			return;
		}
		summary.addEventListener("click", event => {
			event.preventDefault();
			const opening = !details.classList.contains("is-open");
			details.classList.toggle("is-open", opening);
			// 上下边框的厚度，动画的高度按 border-box 算
			const border = details.offsetHeight - details.clientHeight;
			const startHeight = details.offsetHeight;
			details.style.overflow = "hidden";
			if (opening) {
				details.open = true;
			}
			const endHeight = summary.offsetHeight + border + (opening ? answer.offsetHeight : 0);
			animation?.cancel();
			animation = details.animate({ height: [`${startHeight}px`, `${endHeight}px`] }, { duration: 300, easing: "cubic-bezier(0.2, 0.7, 0.2, 1)" });
			if (opening) {
				answer.animate({ opacity: [0, 1], transform: ["translateY(-6px)", "none"] }, { duration: 300, easing: "ease-out" });
			}
			animation.onfinish = () => {
				details.open = opening;
				details.style.overflow = "";
				animation = null;
			};
		});
	});
}

function initVideos() {
	const videos = document.querySelectorAll("video[data-autoplay]");
	if (videos.length === 0) {
		return;
	}
	if (reduceMotion) {
		// 系统设置了减少动画：不自动播放，只显示封面，需要时自己点播放
		videos.forEach(v => {
			v.controls = true;
		});
		return;
	}
	// 进入视野才加载并播放，离开就暂停，省流量也省电
	const observer = new IntersectionObserver(entries => {
		entries.forEach(entry => {
			const video = entry.target;
			if (entry.isIntersecting) {
				video.preload = "auto";
				video.play().catch(err => {
					// 浏览器禁止自动播放时（如省电模式）改成手动播放；播放被随后的暂停打断不算问题
					if (err.name === "NotAllowedError") {
						video.controls = true;
					}
					else if (err.name !== "AbortError") {
						console.error(err);
					}
				});
			}
			else {
				video.pause();
			}
		});
	}, { threshold: 0.25 });
	videos.forEach(v => observer.observe(v));
}

function initReveal() {
	const items = document.querySelectorAll(".reveal");
	if (items.length === 0) {
		return;
	}
	const observer = new IntersectionObserver(entries => {
		entries.forEach(entry => {
			if (entry.isIntersecting) {
				entry.target.classList.add("shown");
				observer.unobserve(entry.target);
			}
		});
	}, { threshold: 0.12 });
	items.forEach(el => observer.observe(el));
}

function initHeroTilt() {
	const screen = document.querySelector(".hero-stage .screen");
	if (!screen || reduceMotion) {
		return;
	}
	// 首屏的演示画面先微微后仰，往下滚动时立起来
	const update = () => {
		const progress = Math.min(window.scrollY / 420, 1);
		screen.style.setProperty("--tilt", `${10 * (1 - progress)}deg`);
		screen.style.setProperty("--tilt-scale", String(0.96 + 0.04 * progress));
	};
	window.addEventListener("scroll", update, { passive: true });
	update();
}

renderHeader();
renderFooter();
applyConfigLinks();
openExternalInNewTab(document);
applyRelease();
initChangelogPage();
initLatestChanges();
initThanksPage();
initFaqAnimation();
initVideos();
initReveal();
initHeroTilt();
