"""Save memory tool — V8.1 single-track canonical assistant.db writer with fail-closed privacy."""

import hashlib
import json
import logging
import os
import re
import sqlite3
import uuid
from dataclasses import dataclass
from datetime import UTC, datetime
from pathlib import Path

from langchain_core.tools import tool

from aemeath_agent.agent.memory_store import (
    NAMESPACE_EPISODES,
    NAMESPACE_FACTS,
    NAMESPACE_PREFERENCES,
    get_memory_store,
)
from aemeath_agent.agent.request_context import RequestSecurityContext, get_request_context

logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class SaveMemoryOutcome:
    """Structured result of canonical DB sync with mutually exclusive outcome states."""

    outcome: str  # "saved" | "queued" | "blocked" | "error"
    allowed_for_plain_cache: bool
    message: str
    memory_id: str = ""
    tier: str = "L0"


_L3_PATTERN = re.compile(
    r"(?i)(密码|银行卡号|信用卡号|身份证号|护照号|助记词|私钥|password|passcode|"
    r"api[\s_-]?key|secret[\s_-]?key|credit[\s_-]?card|ssn|private\s{1,3}key|"
    r"sk-(?:ant-|proj-)?[a-zA-Z0-9_\-]{12,128}|AIza[0-9A-Za-z\-_]{20,64})"
)
_CANDIDATE_CARD_RE = re.compile(r"(?<!\d)\d{4}[-\s]?\d{4}[-\s]?\d{4}[-\s]?\d{4}(?!\d)")
_CANDIDATE_CN_ID_RE = re.compile(r"(?<!\d)\d{17}[\dXx](?!\d)")
_CN_ID_WEIGHTS = (7, 9, 10, 5, 8, 4, 2, 1, 6, 3, 7, 9, 10, 5, 8, 4, 2)
_CN_ID_CHECK_CHARS = "10X98765432"

_ISO_CURRENCY_CODE = r"(?<![A-Za-z])(?:RMB|USD|CNY|EUR|HKD|GBP|JPY)(?![A-Za-z])"
_PREFIX_CURRENCY = r"(?:" + _ISO_CURRENCY_CODE + r"|\$|¥|￥|€|£)"
_POSTFIX_SYMBOL_OR_ISO = (
    r"(?:(?:\$|¥|￥|€|£|" + _ISO_CURRENCY_CODE + r")(?![ \t]{0,3}\d))"
)
_POSTFIX_L2_CURRENCY = (
    r"(?:万元|万块|千元|元|块钱|美元|欧元|英镑|日元|港币|人民币|" + _POSTFIX_SYMBOL_OR_ISO + r")"
)
_CN_FINANCE_KEYWORDS_STRICT = (
    r"月薪|年薪|日薪|时薪|工资|薪资|薪水|薪酬|收入|月预算|奖金|补贴|年终奖|分红|结余|"
    r"存款|积蓄|负债|欠款|房贷|车贷|信用卡账单|银行账户|资产|股票持仓|理财|报税|税前|税后"
)
_EN_FINANCE_KEYWORDS_STRICT = (
    r"(?<![A-Za-z])(?:salar(?:y|ies)|bonus(?:es)?|incomes?|wages?|earnings?|"
    r"compensation|savings?|loans?|debts?|mortgages?|net\s{1,3}worth|"
    r"monthly[ \t]{1,3}budgets?)(?![A-Za-z])"
)
_EN_FINANCE_FILLER = (
    r"\b(?:is|are|was|were|of|at|around|about|approximately|approx|roughly|nearly|to)\b\.?"
)
_CN_FINANCE_FILLER = r"(?:大约是|大概是|约为|大约|大概|左右|是|为|约|有|达|[:：=~≈～\-–—至到])"
_AMOUNT_CURRENCY_OPT = r"(?:" + _PREFIX_CURRENCY + r"[ \t]{0,3})?"
_AMOUNT_NUMBER = r"(?<![\d,，])\d(?:[,，]?\d){0,15}(?:[.．]\d{1,4})?"
_AMOUNT_SUFFIX_OPT = (
    r"(?:[ \t]{0,2}(?:万元|万块|千元|块钱|人民币|美元|欧元|英镑|日元|港币|"
    + _POSTFIX_SYMBOL_OR_ISO
    + r"|万|千|元|块|(?:k|m|w)(?![A-Za-z])))?"
)
_AMOUNT_RANGE_TAIL_OPT = (
    r"(?:[ \t]{0,2}(?:[-–—~～至到]|\bto\b)[ \t]{0,2}"
    + _AMOUNT_CURRENCY_OPT
    + _AMOUNT_NUMBER
    + _AMOUNT_SUFFIX_OPT
    + r")?"
)

_CN_HEALTH_L2 = (
    r"过敏|哮喘|糖尿病|高血压|低血压|高血糖|血压|血糖|心脏病|胃病|偏头痛|病史|病例|体检|诊断|"
    r"住院|手术|吃药|服药|处方|抑郁症|抑郁|焦虑症|焦虑|双相|失眠|心理咨询|看医生|医生|医院|诊所|"
    r"怀孕|生理期|痛经"
)
_EN_HEALTH_L2 = (
    r"\b(?:allergic|allergy|asthma|diabetes|hypertension|medication|prescription|diagnosis|"
    r"surgery|hospital|clinic|doctor|therapy|therapist|anxiety|depression|insomnia|"
    r"migraine|medical(?:[ \t]{1,3}condition)?|chronic[ \t]{1,3}pain)\b"
)

_L2_PATTERN = re.compile(
    r"(?i)("
    + _CN_HEALTH_L2
    + r"|"
    + _CN_FINANCE_KEYWORDS_STRICT
    + r"|预算(?:[ \t]{0,3}"
    + _CN_FINANCE_FILLER
    + r"){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?"
    + _AMOUNT_CURRENCY_OPT
    + r"\d|"
    r"家庭住址|住址|住在|手机号|我叫[\u4e00-\u9fffA-Za-z]{2,8}|"
    + _EN_HEALTH_L2
    + r"|"
    + _EN_FINANCE_KEYWORDS_STRICT
    + r"|(?<![A-Za-z])(?:budgets?|pay)(?![A-Za-z])(?:[ \t]{0,3}(?:"
    + _EN_FINANCE_FILLER
    + r"|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?"
    + _AMOUNT_CURRENCY_OPT
    + r"\d|"
    + _PREFIX_CURRENCY
    + r"[ \t]{0,3}\d(?:[,，]?\d){0,15}|"
    + _AMOUNT_NUMBER
    + r"[ \t]{0,3}"
    + _POSTFIX_L2_CURRENCY
    + r"|home\s{1,3}address|phone\s{1,3}number|"
    r"my\s{1,3}(?:real\s{1,3})?name\s{1,3}is|\b1[3-9]\d{9}\b|"
    r"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}"
    r"(?:\.[A-Za-z0-9-]{1,63}){0,5}\.[A-Za-z]{2,16}\b)"
)
_L1_PATTERN = re.compile(
    r"(?i)(喜欢|不喜欢|讨厌|偏好|习惯|爱吃|不吃|忌口|咖啡|奶茶|作息|早起|熬夜|游戏|音乐|"
    r"\bprefer\b|\bfavorite\b|\bfavourite\b|\bhobby\b|\bcoffee\b|\bspicy\b|\bvegetarian\b)"
)

_WORK_SCOPE_RE = re.compile(
    r"(?i)(工作|项目|代码|会议|飞书|文档|汇报|发布|上线|排期|研发|需求|接口|部署|"
    r"\bwork\b|\bproject\b|\bcode\b|\bmeeting\b|\bfeishu\b|\bsprint\b|\bpr\b|"
    r"\bcommit\b|\bdeploy\b|\brelease\b|\bapi\b|\bwpf\b|\bpython\b|\brust\b)"
)
_HEALTH_SCOPE_RE = re.compile(
    r"(?i)("
    + _CN_HEALTH_L2
    + r"|医嘱|用药|医疗|健康|病|药|花生|青霉素|"
    + _EN_HEALTH_L2
    + r"|\bhealth\b|\bpeanut\b|\bpenicillin\b)"
)
_DINING_SCOPE_RE = re.compile(
    r"(?i)(花生|坚果|海鲜|牛奶|鸡蛋|忌口|过敏|素食|辣|咖啡|奶茶|吃|喝|餐饮|饮食|餐厅|食物|"
    r"早餐|午餐|晚餐|\bdiet\b|\bfood\b|\beat\b|\bdining\b|\brestaurant\b|\ballergy\b|\ballergic\b|"
    r"\bpeanut\b|\bcoffee\b|\bspicy\b|\bvegetarian\b)"
)
_FINANCE_SCOPE_RE = re.compile(
    r"(?i)("
    + _CN_FINANCE_KEYWORDS_STRICT
    + r"|预算|账单|开销|报销|税务|"
    + _EN_FINANCE_KEYWORDS_STRICT
    + r"|(?<![A-Za-z])(?:budgets?|finance|expenses?|tax(?:es)?)(?![A-Za-z])|"
    r"(?<![A-Za-z])pay(?![A-Za-z])(?:[ \t]{0,3}(?:"
    + _EN_FINANCE_FILLER
    + r"|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?"
    + _AMOUNT_CURRENCY_OPT
    + r"\d|"
    + _PREFIX_CURRENCY
    + r"[ \t]{0,3}\d|"
    r"\d[ \t]{0,3}"
    + _POSTFIX_L2_CURRENCY
    + r")"
)
_IDENTITY_SCOPE_RE = re.compile(
    r"(?i)(家庭住址|住址|住在|手机号|电话|邮箱|身份证|真名|本名|我叫|"
    r"home\s{1,3}address|phone\s{1,3}number|email|my\s{1,3}(?:real\s{1,3})?name\s{1,3}is)"
)
_PERSONAL_SCOPE_RE = re.compile(
    r"(?i)(喜欢|讨厌|习惯|爱好|兴趣|作息|早起|熬夜|游戏|音乐|电影|家人|妻子|老婆|丈夫|老公|朋友|"
    r"prefer|favorite|favourite|hobby|lifestyle|family)"
)

_EMAIL_RE = re.compile(
    r"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}"
    r"(?:\.[A-Za-z0-9-]{1,63}){0,5}\.[A-Za-z]{2,16}\b"
)
_CN_PHONE_RE = re.compile(r"(?<!\d)1[3-9]\d{9}(?!\d)")
_INTL_PHONE_RE = re.compile(
    r"(?<!\d)(?:\+\d{1,3}[-\s]?)?\(?\d{3}\)?[-\s]?\d{3,4}[-\s]?\d{4}(?!\d)"
)
_CN_NAME_RE = re.compile(
    r"(?P<prefix>(?:我叫|真名叫|真名是|本名叫|本名是|名字叫|名字是|妻子叫|老婆叫|丈夫叫|老公叫|伴侣叫|朋友叫|医生叫|联系人(?:是|叫)?))"
    r"(?P<name>[\u4e00-\u9fff]{2,4})"
)
_EN_NAME_RE = re.compile(
    r"(?P<prefix>(?:my\s{1,3}(?:real\s{1,3})?name\s{1,3}is|called|wife\s{1,3}is|"
    r"husband\s{1,3}is|doctor\s{1,3}is|dr\.?)[:：]?\s{1,3})"
    r"(?P<name>[A-Z][a-z]{1,32}(?:\s[A-Z][a-z]{1,32})?)",
    re.IGNORECASE,
)
_CN_ADDR_RE = re.compile(
    r"(?:[\u4e00-\u9fff]{2,6}(?:省|市))?[\u4e00-\u9fff]{2,8}(?:区|县|镇|街道)"
    r"[\u4e00-\u9fff0-9\-]{2,24}(?:路|街|道|巷|小区|花园|大厦|广场|苑|号|栋|单元|室)?|"
    r"(?<=住在)[\u4e00-\u9fff0-9\-]{3,20}(?:小区|花园|路|街|号|栋|区|市)?"
)
_EN_ADDR_RE = re.compile(
    r"\b\d{1,5}\s{1,3}[A-Za-z0-9.]{1,20}(?:\s{1,3}[A-Za-z0-9.]{1,20}){0,4}\s{1,3}"
    r"(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Lane|Ln|Drive|Dr|Way|Court|Ct)\.?\b",
    re.IGNORECASE,
)
_KEYWORD_AMOUNT_RE = re.compile(
    r"(?P<prefix>"
    r"(?:"
    + _CN_FINANCE_KEYWORDS_STRICT
    + r"|预算|"
    r"(?<![A-Za-z])(?:net\s{1,3}worth|monthly[ \t]{1,3}budgets?|salar(?:y|ies)|"
    r"bonus(?:es)?|incomes?|budgets?|wages?|earnings?|pay|compensation|"
    r"savings?|loans?|debts?|mortgages?)(?![A-Za-z]))"
    r"(?:[ \t]{0,3}(?:"
    + _CN_FINANCE_FILLER
    + r"|"
    + _EN_FINANCE_FILLER
    + r")){0,3}"
    r"[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?)"
    + _AMOUNT_CURRENCY_OPT
    + _AMOUNT_NUMBER
    + _AMOUNT_SUFFIX_OPT
    + _AMOUNT_RANGE_TAIL_OPT,
    re.IGNORECASE,
)
_PREFIX_AMOUNT_RE = re.compile(
    _PREFIX_CURRENCY
    + r"[ \t]{0,4}"
    + _AMOUNT_NUMBER
    + r"(?:[ \t]{0,2}(?:万元|万块|千元|块钱|万|千|元|块|(?:k|m|w)(?![A-Za-z])))?"
    + _AMOUNT_RANGE_TAIL_OPT,
    re.IGNORECASE,
)
_POSTFIX_AMOUNT_RE = re.compile(
    _AMOUNT_NUMBER
    + r"[ \t]{0,4}"
    r"(?:万元|万块|千元|元|块钱|人民币|美元|欧元|英镑|日元|港币|"
    + _POSTFIX_SYMBOL_OR_ISO
    + r")"
    + _AMOUNT_RANGE_TAIL_OPT,
    re.IGNORECASE,
)
_FINANCE_KEYWORD_CONTEXT_RE = re.compile(
    r"(?i)("
    + _CN_FINANCE_KEYWORDS_STRICT
    + r"|预算(?:[ \t]{0,3}(?:[:：=~≈～\-–—]|大约是|大概是|约为|大约|大概|左右|"
    r"高达|超过|低于|是|为|约|有|达|到|至)){1,3}"
    + r"|预算(?:[ \t]{0,3}"
    + _CN_FINANCE_FILLER
    + r"){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?"
    + _AMOUNT_CURRENCY_OPT
    + r"\d|"
    + _EN_FINANCE_KEYWORDS_STRICT
    + r"|(?<![A-Za-z])(?:budgets?|pay)(?![A-Za-z])(?:[ \t]{0,3}(?:[:：=~≈～\-–—]|"
    r"\b(?:is|are|was|were|around|about|approx\.?|approximately|roughly|near|nearly|"
    r"up[ \t]{1,3}to|at[ \t]{1,3}least|at[ \t]{1,3}most|from|to|of)\b)){1,3}"
    + r"|(?<![A-Za-z])(?:budgets?|pay)(?![A-Za-z])(?:[ \t]{0,3}(?:"
    + _EN_FINANCE_FILLER
    + r"|[:：=~≈～\-–—])){0,3}[ \t]{0,3}(?:(?:\r?\n|\r)[ \t]{0,3})?"
    + _AMOUNT_CURRENCY_OPT
    + r"\d)"
)
_STANDALONE_FINANCE_AMOUNT_RE = re.compile(
    r"(?<![\dA-Za-z_.,，．/\-])"
    r"(?:(?:\d(?:[,，]?\d){1,15}(?:[.．]\d{1,4})?|\d[.．]\d{1,4})"
    r"(?:[ \t]{0,2}(?:[kKmMwW](?![A-Za-z])|万|千))?"
    r"|\d[ \t]{0,2}(?:[kKmMwW](?![A-Za-z])|万|千))"
    r"(?![\dA-Za-z_/\-])"
)
_STANDALONE_YEAR_PREFIX_RE = re.compile(
    r"(?i)(?:\b(?:in|year|since|until|during|circa)\b[ \t]{1,3})$"
)
_STANDALONE_LABEL_PREFIX_RE = re.compile(
    r"(?i)(?:\b(?:room|rm\.?|floor|suite|apt\.?|unit|building|bldg\.?|"
    r"port|line|step|chapter|section|version|ver\.?|issue|pr)\b[ \t]{1,3})$"
)
_FOUR_DIGIT_YEAR_RE = re.compile(r"^(?:19|20)\d{2}$")
_FINANCE_SHORTHAND_UNIT_TAIL_RE = re.compile(r"(?:[kKmMwW]|万|千)$")
_CN_ORG_RE = re.compile(r"[\u4e00-\u9fff]{2,10}(?:医院|诊所|银行|有限公司|股份有限公司|集团)")

_CANONICAL_CATEGORIES = frozenset(
    {
        "fact",
        "preference",
        "episode",
        "profile",
        "constraint",
        "goal",
        "skill",
        "event",
        "general",
    }
)
_PLURAL_CATEGORY_MAP: dict[str, str] = {
    "facts": "fact",
    "preferences": "preference",
    "episodes": "episode",
    "profiles": "profile",
    "constraints": "constraint",
    "goals": "goal",
    "skills": "skill",
    "events": "event",
}


def _normalize_canonical_category(raw: str | None) -> str:
    """Enforce strict canonical category allowlist; collapse unknown/free-text to 'fact'."""
    cleaned = (raw or "").strip().lower()
    if not cleaned:
        return "fact"
    mapped = _PLURAL_CATEGORY_MAP.get(cleaned, cleaned)
    if mapped in _CANONICAL_CATEGORIES:
        return mapped
    return "fact"


def _is_valid_luhn(raw: str) -> bool:
    digits = [int(ch) for ch in raw if ch.isdigit()]
    if len(digits) != 16 or len(set(digits)) == 1:
        return False
    total = 0
    for idx, d in enumerate(reversed(digits)):
        if idx % 2 == 1:
            d *= 2
            if d > 9:
                d -= 9
        total += d
    return total % 10 == 0


def _is_valid_cn_id(raw: str) -> bool:
    s = raw.strip()
    if len(s) != 18 or not s[:17].isdigit() or s[:17] == "0" * 17:
        return False
    total = sum(int(s[i]) * _CN_ID_WEIGHTS[i] for i in range(17))
    return s[17].upper() == _CN_ID_CHECK_CHARS[total % 11]


def _collapse_horizontal_whitespace(text: str) -> str:
    """O(N) non-regex horizontal whitespace normalizer preserving newlines."""
    if not text:
        return ""
    out: list[str] = []
    prev_space = False
    for ch in text:
        if ch in ("\r", "\n"):
            out.append(ch)
            prev_space = False
            continue
        if ch in (" ", "\t", "\u00a0", "\u3000"):
            if not prev_space:
                out.append(" ")
                prev_space = True
            continue
        out.append(ch)
        prev_space = False
    return "".join(out)


def _is_non_finance_standalone_match(norm: str, match: re.Match[str]) -> bool:
    """Return True when a standalone numeric token is a calendar year or room/label."""
    prefix = norm[max(0, match.start() - 24) : match.start()]
    suffix = norm[match.end() : match.end() + 4]
    val = match.group(0)
    if _FOUR_DIGIT_YEAR_RE.match(val) and (
        _STANDALONE_YEAR_PREFIX_RE.search(prefix) or suffix.startswith("年")
    ):
        return True
    if not _FINANCE_SHORTHAND_UNIT_TAIL_RE.search(val) and _STANDALONE_LABEL_PREFIX_RE.search(
        prefix
    ):
        return True
    return False


def _has_standalone_finance_amount(norm: str) -> bool:
    for m in _STANDALONE_FINANCE_AMOUNT_RE.finditer(norm):
        if not _is_non_finance_standalone_match(norm, m):
            return True
    return False


def _split_paragraphs_with_separators(text: str) -> list[tuple[str, bool]]:
    """Atomic O(N) paragraph splitter treating CRLF as ONE line break and preserving separators."""
    lines: list[tuple[str, str]] = []
    pos = 0
    n = len(text)
    while pos < n:
        start = pos
        while pos < n and text[pos] not in ("\r", "\n"):
            pos += 1
        content = text[start:pos]
        lb = ""
        if pos < n:
            if text[pos] == "\r" and pos + 1 < n and text[pos + 1] == "\n":
                lb = "\r\n"
                pos += 2
            else:
                lb = text[pos]
                pos += 1
        lines.append((content, lb))

    parts: list[tuple[str, bool]] = []
    buf: list[str] = []
    cur_is_sep = False
    has_cur = False

    for i, (line_content, lb) in enumerate(lines):
        is_blank = not line_content.strip()
        if not is_blank:
            if has_cur and cur_is_sep:
                parts.append(("".join(buf), True))
                buf.clear()
            cur_is_sep = False
            has_cur = True
            buf.append(line_content)
            if i + 1 < len(lines) and lines[i + 1][0].strip():
                buf.append(lb)
            elif lb:
                parts.append(("".join(buf), False))
                buf.clear()
                cur_is_sep = True
                buf.append(lb)
        else:
            if has_cur and not cur_is_sep:
                parts.append(("".join(buf), False))
                buf.clear()
            cur_is_sep = True
            has_cur = True
            buf.append(line_content)
            buf.append(lb)

    if has_cur and buf:
        parts.append(("".join(buf), cur_is_sep))
    return parts


def _has_unified_finance_signal(norm: str) -> bool:
    """Unified per-paragraph finance predicate shared by classify, scope inference, and masking."""
    if not norm:
        return False
    for para, is_sep in _split_paragraphs_with_separators(norm):
        if is_sep:
            continue
        if _FINANCE_KEYWORD_CONTEXT_RE.search(para) and (
            _PREFIX_AMOUNT_RE.search(para)
            or _POSTFIX_AMOUNT_RE.search(para)
            or _has_standalone_finance_amount(para)
        ):
            return True
    return False


def _merge_canonical_tags(caller_tags: list[str] | None, inferred_scopes: list[str]) -> list[str]:
    """Union caller tags with inferred canonical scopes, dropping 'general' if specific exist."""
    merged: list[str] = []
    for raw in list(caller_tags or []) + list(inferred_scopes):
        cleaned = (raw or "").strip().lower()
        if cleaned and cleaned not in merged:
            merged.append(cleaned)
    if len(merged) > 1:
        merged = [t for t in merged if t != "general"]
    return merged or ["general"]


def _mask_l2_pii_paragraph(raw_para: str) -> str:
    text = raw_para
    text = _EMAIL_RE.sub("[CONTACT_REDACTED]", text)
    text = _CN_PHONE_RE.sub("[PHONE_REDACTED]", text)
    text = _INTL_PHONE_RE.sub("[PHONE_REDACTED]", text)
    text = _CN_NAME_RE.sub(r"\g<prefix>[PERSON_REDACTED]", text)
    text = _EN_NAME_RE.sub(r"\g<prefix>[PERSON_REDACTED]", text)
    text = _CN_ADDR_RE.sub("[ADDRESS_REDACTED]", text)
    text = _EN_ADDR_RE.sub("[ADDRESS_REDACTED]", text)
    text = _KEYWORD_AMOUNT_RE.sub(r"\g<prefix>[AMOUNT_REDACTED]", text)
    for _ in range(4):
        updated = _PREFIX_AMOUNT_RE.sub("[AMOUNT_REDACTED]", text)
        if updated == text:
            break
        text = updated
    text = _POSTFIX_AMOUNT_RE.sub("[AMOUNT_REDACTED]", text)
    if _FINANCE_KEYWORD_CONTEXT_RE.search(raw_para):
        current_text = text
        text = _STANDALONE_FINANCE_AMOUNT_RE.sub(
            lambda m: m.group(0)
            if _is_non_finance_standalone_match(current_text, m)
            else "[AMOUNT_REDACTED]",
            current_text,
        )
    text = _CN_ORG_RE.sub("[ORG_REDACTED]", text)
    return text


def _mask_l2_pii_summary(content: str) -> str:
    """Scrub direct L2 PII per paragraph before queuing into pending_memory_proposals."""
    norm = _collapse_horizontal_whitespace((content or "").strip())
    if not norm:
        return "[L2 Redacted Pending Approval]"

    parts = _split_paragraphs_with_separators(norm)
    masked_parts = [
        part if is_sep else _mask_l2_pii_paragraph(part) for part, is_sep in parts
    ]
    text = " ".join("".join(masked_parts).split())
    return f"[L2 Redacted Pending Approval] {text}"[:260]


def _expand_fts_with_cjk_bigrams(text: str) -> str:
    from aemeath_agent.tools.retrieve_memory import _extract_cjk_bigrams

    bigrams = _extract_cjk_bigrams(text, max_bigrams=500)
    return f"{text}\n{' '.join(bigrams)}" if bigrams else text


def _compute_content_hash(content: str) -> str:
    normalized = (content or "").strip().lower()
    if not normalized:
        return ""
    return hashlib.sha256(normalized.encode("utf-8")).hexdigest()


def _classify_sensitivity(content: str, category: str) -> str:
    text = _collapse_horizontal_whitespace((content or "").strip())
    cat = (category or "").strip().lower()
    has_validated_l3_id = any(
        _is_valid_cn_id(m.group(0)) for m in _CANDIDATE_CN_ID_RE.finditer(text)
    ) or any(_is_valid_luhn(m.group(0)) for m in _CANDIDATE_CARD_RE.finditer(text))
    if _L3_PATTERN.search(text) or has_validated_l3_id or cat in ("secret", "credential", "vault"):
        return "L3"
    if (
        _L2_PATTERN.search(text)
        or _has_unified_finance_signal(text)
        or cat in ("health", "finance", "private", "medical")
    ):
        return "L2"
    if _L1_PATTERN.search(text) or cat in ("preference", "preferences", "hobby", "lifestyle"):
        return "L1"
    return "L0"


def _infer_scope_tags(content: str, category: str = "") -> list[str]:
    """Infer contextual integrity scope tags aligned with C# PrivacySensitivityClassifier."""
    text = _collapse_horizontal_whitespace((content or "").strip())
    cat = (category or "").strip().lower()
    scopes: list[str] = []

    def _add(tag: str) -> None:
        if tag not in scopes:
            scopes.append(tag)

    if cat in ("work", "occupation") or _WORK_SCOPE_RE.search(text):
        _add("work")
    if cat in ("health", "medical") or _HEALTH_SCOPE_RE.search(text):
        _add("health")
    if cat in ("dining", "diet", "food") or _DINING_SCOPE_RE.search(text):
        _add("dining")
    if cat == "finance" or _FINANCE_SCOPE_RE.search(text) or _has_unified_finance_signal(text):
        _add("finance")
    if cat in ("identity", "name") or _IDENTITY_SCOPE_RE.search(text):
        _add("identity")
    if not scopes and (
        cat in ("preference", "preferences", "hobby", "lifestyle")
        or _PERSONAL_SCOPE_RE.search(text)
    ):
        _add("personal")

    if not scopes:
        scopes.append("general")
    return scopes


def _resolve_assistant_db() -> Path | None:
    data_dir = os.environ.get("AEMEATH_DATA_DIR", "").strip()
    if not data_dir:
        return None
    candidate = Path(data_dir).expanduser().resolve() / "assistant.db"
    return candidate if candidate.exists() else None


def _is_canonical_data_dir_configured() -> bool:
    return bool(os.environ.get("AEMEATH_DATA_DIR", "").strip())


def _table_columns(conn: sqlite3.Connection, table_name: str) -> set[str]:
    rows = conn.execute(f"PRAGMA table_info({table_name})").fetchall()
    return {r[1] for r in rows}


def _table_exists(conn: sqlite3.Connection, table_name: str) -> bool:
    row = conn.execute(
        "SELECT COUNT(1) FROM sqlite_master WHERE name = ?",
        (table_name,),
    ).fetchone()
    return bool(row and row[0] > 0)


def _is_host_bridge_attached() -> tuple[bool, int, str]:
    """Return (attached, port, token) when the sidecar is connected to the WPF host."""
    from aemeath_agent.config import get_settings

    settings = get_settings()
    token = (settings.wpf_internal_token or "").strip()
    port = int(settings.wpf_internal_port or 0)
    return bool(token), port, token


def _parse_host_proposal_response(data: object) -> SaveMemoryOutcome:
    """Translate WPF /internal/memory/propose JSON response into a SaveMemoryOutcome."""
    if not isinstance(data, dict):
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Host memory proposal returned invalid payload; refusing direct SQLite write.",
            tier="L2",
        )
    status = str(data.get("status", "")).strip().lower()
    if status == "queued":
        if data.get("is_encrypted") is not True:
            return SaveMemoryOutcome(
                outcome="error",
                allowed_for_plain_cache=False,
                message="Host memory proposal was not encrypted; refusing direct SQLite write.",
                tier="L2",
            )
        raw_proposal_id = data.get("proposal_id")
        if not isinstance(raw_proposal_id, str) or not raw_proposal_id.strip():
            return SaveMemoryOutcome(
                outcome="error",
                allowed_for_plain_cache=False,
                message=(
                    "Host memory proposal returned empty proposal_id; "
                    "refusing direct SQLite write."
                ),
                tier="L2",
            )
        proposal_id = raw_proposal_id.strip()
        resp_tier = str(data.get("sensitivity_tier") or "L2")
        return SaveMemoryOutcome(
            outcome="queued",
            allowed_for_plain_cache=False,
            message=f"Queued encrypted L2 private memory via host ({proposal_id}).",
            memory_id=proposal_id,
            tier=resp_tier,
        )
    if status == "skipped":
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Skipped by host memory policy (duplicate, tombstoned, or L3).",
            tier="L2",
        )
    return SaveMemoryOutcome(
        outcome="error",
        allowed_for_plain_cache=False,
        message=f"Unexpected host memory proposal status '{status}'; refusing direct SQLite write.",
        tier="L2",
    )


def _delegate_l2_proposal_to_host_sync(
    content: str,
    category: str,
    tags: list[str] | None = None,
) -> SaveMemoryOutcome:
    """Delegate an L2 proposal to WPF host over loopback HTTP (sync); fail closed on error."""
    import httpx

    from aemeath_agent.bridge.wpf_client import WpfBridgeClient

    _attached, port, token = _is_host_bridge_attached()
    if port <= 0:
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Host bridge port is invalid; refusing direct SQLite L2 write.",
            tier="L2",
        )

    canonical_cat = _normalize_canonical_category(category)
    client = WpfBridgeClient(base_url=f"http://127.0.0.1:{port}", auth_token=token)
    try:
        data = client.propose_memory_sync(
            content=content,
            category=canonical_cat,
            tags=tags or [],
            source="sidecar",
        )
        return _parse_host_proposal_response(data)
    except httpx.HTTPStatusError as exc:
        logger.warning(
            "Host L2 memory proposal rejected with HTTP %s [category=%s]",
            exc.response.status_code,
            canonical_cat,
        )
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message=(
                f"Host encrypted L2 proposal failed (HTTP {exc.response.status_code}); "
                "refusing direct SQLite fallback."
            ),
            tier="L2",
        )
    except Exception:
        logger.warning("Host L2 memory proposal bridge call failed [category=%s]", canonical_cat)
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Host encrypted L2 proposal unreachable; refusing direct SQLite fallback.",
            tier="L2",
        )


async def _delegate_l2_proposal_to_host_async(
    content: str,
    category: str,
    tags: list[str] | None = None,
) -> SaveMemoryOutcome:
    """Delegate an L2 proposal to WPF host over loopback HTTP (async); fail closed on error."""
    import httpx

    from aemeath_agent.bridge.wpf_client import WpfBridgeClient

    _attached, port, token = _is_host_bridge_attached()
    if port <= 0:
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Host bridge port is invalid; refusing direct SQLite L2 write.",
            tier="L2",
        )

    canonical_cat = _normalize_canonical_category(category)
    client = WpfBridgeClient(base_url=f"http://127.0.0.1:{port}", auth_token=token)
    try:
        data = await client.propose_memory(
            content=content,
            category=canonical_cat,
            tags=tags or [],
            source="sidecar",
        )
        return _parse_host_proposal_response(data)
    except httpx.HTTPStatusError as exc:
        logger.warning(
            "Host L2 memory proposal rejected with HTTP %s [category=%s]",
            exc.response.status_code,
            canonical_cat,
        )
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message=(
                f"Host encrypted L2 proposal failed (HTTP {exc.response.status_code}); "
                "refusing direct SQLite fallback."
            ),
            tier="L2",
        )
    except Exception:
        logger.warning("Host L2 memory proposal bridge call failed [category=%s]", canonical_cat)
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Host encrypted L2 proposal unreachable; refusing direct SQLite fallback.",
            tier="L2",
        )


def _sync_to_canonical_db_detailed(
    content: str,
    category: str,
    source: str = "python_agent",
    *,
    tags: list[str] | None = None,
    ctx: RequestSecurityContext | None = None,
) -> SaveMemoryOutcome:
    """Enforce V8.1 incognito/taint/privacy rules and sync fail-closed with assistant.db.

    - Incognito turns strictly block all writes.
    - L3 secrets are always blocked (Vault-only).
    - When attached to the WPF host (`wpf_internal_token` non-empty), L2 items are
      delegated to `POST /internal/memory/propose` for encrypted host persistence
      and NEVER fall back to direct SQLite writes.
    - Standalone L2 items NEVER fall back to plaintext memory_items, JSON memory_store,
      or ChromaDB when assistant.db or pending_memory_proposals is missing or SQL fails.
    - Standalone L0/L1 tests (without AEMEATH_DATA_DIR) continue to succeed cleanly.
    """
    active_ctx = ctx or get_request_context()
    if active_ctx.is_incognito:
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: incognito mode disables persistent memory writes.",
            tier="L0",
        )

    tier = _classify_sensitivity(content, category)
    if tier == "L3":
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: L3 secrets must be stored exclusively via local Knowledge Vault.",
            tier="L3",
        )

    if active_ctx.tainted:
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: untrusted external context cannot write persistent memories.",
            tier=tier,
        )

    host_attached, _port, _token = _is_host_bridge_attached()
    if tier == "L2" and host_attached:
        merged_tags = _merge_canonical_tags(tags, _infer_scope_tags(content, category))
        return _delegate_l2_proposal_to_host_sync(
            content, _normalize_canonical_category(category), tags=merged_tags
        )

    db_path = _resolve_assistant_db()
    if db_path is None:
        if tier == "L2":
            return SaveMemoryOutcome(
                outcome="blocked",
                allowed_for_plain_cache=False,
                message=(
                    "Blocked: canonical assistant.db is unavailable; "
                    "L2 memories cannot be persisted to plain fallback stores."
                ),
                tier="L2",
            )
        if _is_canonical_data_dir_configured():
            return SaveMemoryOutcome(
                outcome="error",
                allowed_for_plain_cache=False,
                message=(
                    "Canonical assistant.db is configured via AEMEATH_DATA_DIR "
                    "but does not exist; refusing fallback write."
                ),
                tier=tier,
            )
        return SaveMemoryOutcome(
            outcome="saved",
            allowed_for_plain_cache=True,
            message="",
            tier=tier,
        )

    content_hash = _compute_content_hash(content)
    scopes = _infer_scope_tags(content, category)
    scope_tags_json = json.dumps(scopes, ensure_ascii=False)

    conn: sqlite3.Connection | None = None
    try:
        conn = sqlite3.connect(str(db_path), timeout=5.0)
        conn.execute("PRAGMA secure_delete=ON;")
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA busy_timeout=5000;")

        if not _table_exists(conn, "memory_items"):
            return SaveMemoryOutcome(
                outcome="error",
                allowed_for_plain_cache=False,
                message="Canonical memory_items table missing; refusing fallback write.",
                tier=tier,
            )

        cols = _table_columns(conn, "memory_items")
        has_hash = "content_hash" in cols

        if has_hash:
            row = conn.execute(
                """
                SELECT COUNT(1) FROM memory_items
                WHERE status = 'forgotten' AND prevent_relearn = 1
                  AND (LOWER(TRIM(content)) = LOWER(TRIM(?))
                       OR (content_hash != '' AND content_hash = ?))
                """,
                (content, content_hash),
            ).fetchone()
        else:
            row = conn.execute(
                """
                SELECT COUNT(1) FROM memory_items
                WHERE status = 'forgotten' AND prevent_relearn = 1
                  AND LOWER(TRIM(content)) = LOWER(TRIM(?))
                """,
                (content,),
            ).fetchone()

        if row and row[0] > 0:
            return SaveMemoryOutcome(
                outcome="blocked",
                allowed_for_plain_cache=False,
                message="Blocked by Memory Center prevent-relearn tombstone.",
                tier=tier,
            )

        now_iso = datetime.now(UTC).isoformat().replace("+00:00", "Z")
        canonical_cat = _normalize_canonical_category(category)

        # Option A + V8.1 P0-05 fail-closed: L2 NEVER writes raw PII to memory_items/JSON/Chroma.
        if tier == "L2":
            if not _table_exists(conn, "pending_memory_proposals"):
                return SaveMemoryOutcome(
                    outcome="error",
                    allowed_for_plain_cache=False,
                    message=(
                        "Canonical pending_memory_proposals table missing; "
                        "refusing plaintext L2 storage."
                    ),
                    tier="L2",
                )
            prop_id = uuid.uuid4().hex[:12]
            masked_summary = _mask_l2_pii_summary(content)
            prop_cols = _table_columns(conn, "pending_memory_proposals")
            if "proposal_kind" in prop_cols and "aad_version" in prop_cols:
                conn.execute(
                    """
                    INSERT INTO pending_memory_proposals(
                        id, proposed_content, category, memory_type, memory_key,
                        sensitivity_tier, scope_tags, scene_key, confidence,
                        evidence_quote, is_encrypted, ciphertext_blob, nonce_b64,
                        tag_b64, proposal_kind, conflicting_memory_id, aad_version,
                        status, created_at_utc, resolved_at_utc
                    )
                    VALUES(?, ?, ?, 'belief', '', 'L2', ?, 'personal_private',
                           0.72, '', 0, NULL, '', '', 'sensitive_l2', '', 0, 'pending', ?, NULL)
                    """,
                    (prop_id, masked_summary, canonical_cat, scope_tags_json, now_iso),
                )
            else:
                conn.execute(
                    """
                    INSERT INTO pending_memory_proposals(
                        id, proposed_content, category, memory_type, memory_key,
                        sensitivity_tier, scope_tags, scene_key, confidence,
                        evidence_quote, is_encrypted, ciphertext_blob, nonce_b64,
                        tag_b64, status, created_at_utc, resolved_at_utc
                    )
                    VALUES(?, ?, ?, 'belief', '', 'L2', ?, 'personal_private',
                           0.72, '', 0, NULL, '', '', 'pending', ?, NULL)
                    """,
                    (prop_id, masked_summary, canonical_cat, scope_tags_json, now_iso),
                )
            conn.commit()
            return SaveMemoryOutcome(
                outcome="queued",
                allowed_for_plain_cache=False,
                message=f"Queued L2 private memory for confirmation ({prop_id}).",
                memory_id=prop_id,
                tier="L2",
            )

        rev_row = conn.execute("SELECT COALESCE(MAX(revision), 0) + 1 FROM memory_items").fetchone()
        next_rev = int(rev_row[0]) if rev_row else 1
        mem_id = uuid.uuid4().hex[:12]

        if has_hash and "sensitivity_tier" in cols and "scope_tags" in cols:
            conn.execute(
                """
                INSERT INTO memory_items(
                    id, category, memory_key, content, confidence, provenance,
                    revision, status, prevent_relearn, expires_at_utc,
                    sensitivity_tier, scope_tags, content_hash, created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, 0.80, ?, ?, 'active', 0, NULL, ?, ?, ?, ?, ?)
                """,
                (
                    mem_id,
                    canonical_cat,
                    content,
                    source,
                    next_rev,
                    tier,
                    scope_tags_json,
                    content_hash,
                    now_iso,
                    now_iso,
                ),
            )
        elif has_hash and "sensitivity_tier" in cols:
            conn.execute(
                """
                INSERT INTO memory_items(
                    id, category, memory_key, content, confidence, provenance,
                    revision, status, prevent_relearn, expires_at_utc,
                    sensitivity_tier, content_hash, created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, 0.80, ?, ?, 'active', 0, NULL, ?, ?, ?, ?)
                """,
                (
                    mem_id,
                    canonical_cat,
                    content,
                    source,
                    next_rev,
                    tier,
                    content_hash,
                    now_iso,
                    now_iso,
                ),
            )
        else:
            conn.execute(
                """
                INSERT INTO memory_items(
                    id, category, memory_key, content, confidence, provenance,
                    revision, status, prevent_relearn, expires_at_utc,
                    created_at_utc, updated_at_utc
                )
                VALUES(?, ?, '', ?, 0.80, ?, ?, 'active', 0, NULL, ?, ?)
                """,
                (mem_id, canonical_cat, content, source, next_rev, now_iso, now_iso),
            )

        if _table_exists(conn, "memory_fts"):
            conn.execute(
                "INSERT INTO memory_fts(memory_id, content_text) VALUES(?, ?)",
                (mem_id, _expand_fts_with_cjk_bigrams(f"{canonical_cat} {content}")),
            )

        conn.commit()
        return SaveMemoryOutcome(
            outcome="saved",
            allowed_for_plain_cache=True,
            message=mem_id,
            memory_id=mem_id,
            tier=tier,
        )
    except Exception:
        logger.exception(
            "Canonical SQLite memory sync failed [tier=%s category=%s]",
            tier,
            _normalize_canonical_category(category),
        )
        return SaveMemoryOutcome(
            outcome="error",
            allowed_for_plain_cache=False,
            message="Canonical SQLite memory sync failed; refusing fallback write.",
            tier=tier,
        )
    finally:
        if conn is not None:
            conn.close()


async def _sync_to_canonical_db_detailed_async(
    content: str,
    category: str,
    source: str = "python_agent",
    *,
    tags: list[str] | None = None,
    ctx: RequestSecurityContext | None = None,
) -> SaveMemoryOutcome:
    """Async canonical sync that delegates L2 proposals to WPF host without blocking the loop."""
    active_ctx = ctx or get_request_context()
    if active_ctx.is_incognito:
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: incognito mode disables persistent memory writes.",
            tier="L0",
        )

    tier = _classify_sensitivity(content, category)
    if tier == "L3":
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: L3 secrets must be stored exclusively via local Knowledge Vault.",
            tier="L3",
        )

    if active_ctx.tainted:
        return SaveMemoryOutcome(
            outcome="blocked",
            allowed_for_plain_cache=False,
            message="Blocked: untrusted external context cannot write persistent memories.",
            tier=tier,
        )

    host_attached, _port, _token = _is_host_bridge_attached()
    if tier == "L2" and host_attached:
        merged_tags = _merge_canonical_tags(tags, _infer_scope_tags(content, category))
        return await _delegate_l2_proposal_to_host_async(
            content, _normalize_canonical_category(category), tags=merged_tags
        )

    return _sync_to_canonical_db_detailed(
        content, category, source=source, tags=tags, ctx=active_ctx
    )


def _sync_to_canonical_db(
    content: str,
    category: str,
    source: str = "python_agent",
) -> tuple[bool, str]:
    """Compatibility wrapper returning (allowed_for_plain_cache, reason_or_id)."""
    res = _sync_to_canonical_db_detailed(content, category, source=source)
    return res.allowed_for_plain_cache, (res.memory_id if res.outcome == "saved" else res.message)


@tool
def save_memory(content: str, category: str = "facts", tags: str = "") -> str:
    """Save an important fact, preference, or memorable moment about the user.

    Use this when you learn something worth remembering for future conversations,
    such as the user's name, occupation, interests, or a significant event.

    Args:
        content: The information to remember.
        category: One of 'facts', 'episodes', 'preferences'.
        tags: Comma-separated topic tags for easier retrieval (e.g. "name,personal").
    """
    try:
        tag_list = [t.strip() for t in tags.split(",") if t.strip()] if tags else []
        res = _sync_to_canonical_db_detailed(
            content, category, source="python_agent", tags=tag_list
        )
        if not res.allowed_for_plain_cache:
            status_map = {
                "queued": "pending_confirmation",
                "blocked": "blocked",
                "error": "error",
            }
            status = status_map.get(res.outcome, "blocked")
            logger.info(
                "Memory write %s [tier=%s category=%s]",
                res.outcome,
                res.tier,
                _normalize_canonical_category(category),
            )
            return json.dumps(
                {
                    "status": status,
                    "outcome": res.outcome,
                    "tier": res.tier,
                    "memory_id": res.memory_id,
                    "message": res.message,
                }
            )

        canonical_cat = _normalize_canonical_category(category)

        # Keep legacy fallback store updated only when canonical SQLite is absent (standalone L0/L1)
        if _resolve_assistant_db() is None and not _is_canonical_data_dir_configured():
            store = get_memory_store()
            namespace_map = {
                "fact": NAMESPACE_FACTS,
                "episode": NAMESPACE_EPISODES,
                "preference": NAMESPACE_PREFERENCES,
            }
            namespace = namespace_map.get(canonical_cat, NAMESPACE_FACTS)
            store.put(
                namespace,
                str(uuid.uuid4()),
                {
                    "content": content,
                    "tags": tag_list,
                    "content_hash": _compute_content_hash(content),
                },
            )
            _upsert_to_chromadb(content, canonical_cat, tag_list)

        logger.info(
            "Saved memory [outcome=%s tier=%s category=%s id=%s]",
            res.outcome,
            res.tier,
            canonical_cat,
            res.memory_id or "standalone",
        )
        return json.dumps(
            {
                "status": "success",
                "outcome": "saved",
                "tier": res.tier,
                "memory_id": res.memory_id,
                "message": f"Remembered: {content[:100]}",
            }
        )
    except Exception as e:
        logger.exception(
            "Save memory failed [category=%s]", _normalize_canonical_category(category)
        )
        return json.dumps({"status": "error", "outcome": "error", "message": str(e)})


def _upsert_to_chromadb(content: str, category: str, tags: list[str]) -> None:
    """Store the memory in ChromaDB for semantic search, with basic dedup."""
    try:
        from aemeath_agent.rag.memory_vectorstore import get_memory_vectorstore

        vs = get_memory_vectorstore()
        if vs is None:
            return

        try:
            existing = vs.similarity_search_with_relevance_scores(content, k=1)
            if existing:
                _doc, score = existing[0]
                if score > 0.85:
                    logger.info(
                        "Skipping ChromaDB upsert — similar memory exists (score=%.2f)", score
                    )
                    return
        except Exception:
            pass

        doc_id = str(uuid.uuid4())
        now_iso = datetime.now(UTC).isoformat()
        metadata = {
            "id": doc_id,
            "type": _normalize_canonical_category(category),
            "importance": 0.6,
            "created_at": now_iso,
            "source": "agent_save",
            "tags": ",".join(tags) if tags else "",
        }
        vs.add_texts(
            texts=[content],
            metadatas=[metadata],
            ids=[doc_id],
        )
    except Exception:
        logger.exception("ChromaDB upsert failed (non-fatal)")
