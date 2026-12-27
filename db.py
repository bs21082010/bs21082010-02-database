#!/usr/bin/env python3
"""Tiny relational database: tables, insert/select/update/delete, where ops, order/limit, join, index, persist."""
import json, os, shlex

def parse_value(v):
    v=v.strip()
    if v.lower() == 'null': return None
    if v.lower() == 'true': return True
    if v.lower() == 'false': return False
    if (v.startswith("'") and v.endswith("'")) or (v.startswith('"') and v.endswith('"')):
        return v[1:-1]
    try:
        if '.' in v: return float(v)
        return int(v)
    except: return v

def parse_where(expr):
    # supports: col = val, col != val, col > val, col < val, col >= val, col <= val, AND
    if not expr: return None
    parts = [p.strip() for p in expr.replace(' and ', ' AND ').split(' AND ')]
    conds=[]
    for p in parts:
        for op in ('!=','>=','<=','=','>','<'):
            if op in p:
                k,v = p.split(op,1)
                conds.append((k.strip(), op, parse_value(v)))
                break
    return conds

def match_conds(row, conds):
    if not conds: return True
    for k,op,v in conds:
        rv = row.get(k)
        if op=='=' and not (rv==v): return False
        elif op=='!=' and not (rv!=v): return False
        elif op=='>' and not (rv is not None and rv>v): return False
        elif op=='<' and not (rv is not None and rv<v): return False
        elif op=='>=' and not (rv is not None and rv>=v): return False
        elif op=='<=' and not (rv is not None and rv<=v): return False
    return True

class Table:
    def __init__(self, name, columns, primary_key=None):
        self.name = name
        self.columns = columns[:]
        self.primary_key = primary_key
        self.rows = []
        self.indexes = {}
    def create_index(self, col):
        idx = {}
        for i, r in enumerate(self.rows):
            idx.setdefault(r.get(col), []).append(i)
        self.indexes[col] = idx
        return idx
    def insert(self, row):
        rec = {c: row.get(c) for c in self.columns}
        if self.primary_key:
            pk=self.primary_key
            for r in self.rows:
                if r.get(pk) == rec.get(pk):
                    raise ValueError(f"duplicate primary key {pk}={rec.get(pk)!r}")
        i = len(self.rows)
        self.rows.append(rec)
        for col, idx in self.indexes.items():
            idx.setdefault(rec.get(col), []).append(i)
        return i
    def select(self, where=None, columns=None, order_by=None, limit=None):
        cols = columns or self.columns
        conds = parse_where(where) if isinstance(where,str) else where
        # index optimization for single equality
        rows_iter = None
        if conds and len(conds)==1 and conds[0][1]=='=':
            k,_,v = conds[0]
            if k in self.indexes:
                rows_iter = [self.rows[i] for i in self.indexes[k].get(v,[])]
        if rows_iter is None: rows_iter = list(self.rows)
        out = []
        for r in rows_iter:
            if match_conds(r, conds):
                out.append({c: r.get(c) for c in cols})
        if order_by:
            desc = order_by.startswith('-')
            key = order_by.lstrip('-')
            out.sort(key=lambda r: (r.get(key) is None, r.get(key)), reverse=desc)
        if limit is not None: out = out[:limit]
        return out
    def update(self, where, patch):
        conds = parse_where(where) if isinstance(where,str) else where
        n=0
        for r in self.rows:
            if match_conds(r, conds):
                r.update({k:v for k,v in patch.items() if k in self.columns})
                n+=1
        for col in list(self.indexes.keys()): self.create_index(col)
        return n
    def delete(self, where):
        conds = parse_where(where) if isinstance(where,str) else where
        before = len(self.rows)
        self.rows = [r for r in self.rows if not match_conds(r, conds)]
        for col in list(self.indexes.keys()): self.create_index(col)
        return before - len(self.rows)

class Database:
    def __init__(self, path=None):
        self.tables = {}
        self.path = path
        if path and os.path.exists(path): self.load(path)
    def create_table(self, name, columns, primary_key=None):
        t = Table(name, columns, primary_key=primary_key)
        self.tables[name] = t
        return t
    def execute(self, cmd):
        cmd = cmd.strip().rstrip(";")
        low = cmd.lower()
        if low.startswith("create table"):
            name = cmd.split()[2]
            cols_raw = cmd[cmd.find("(")+1:cmd.rfind(")")]
            cols=[]; pk=None
            for c in cols_raw.split(","):
                c=c.strip()
                if ' primary key' in c.lower():
                    c = c[:c.lower().find(' primary key')].strip()
                    pk=c
                cols.append(c)
            self.create_table(name, cols, primary_key=pk)
            return f"OK table {name} pk={pk}"
        if low.startswith("insert into"):
            name = cmd.split()[2]
            rest = cmd[cmd.lower().find(name)+len(name):].strip()
            cols_part = rest[rest.find("(")+1:rest.find(")")]
            cols = [c.strip() for c in cols_part.split(",")]
            vals_part = rest.lower().find("values")
            vals_str = rest[vals_part+6:].strip()
            vals_str = vals_str[vals_str.find("(")+1:vals_str.rfind(")")]
            vals = []
            # simple split respecting quotes
            cur=''; inq=None
            for ch in vals_str:
                if ch in ("'",'"'):
                    if inq==ch: inq=None
                    elif inq is None: inq=ch
                    cur+=ch
                elif ch==',' and inq is None:
                    vals.append(parse_value(cur)); cur=''
                else: cur+=ch
            if cur.strip(): vals.append(parse_value(cur))
            row = dict(zip(cols, vals))
            i = self.tables[name].insert(row)
            return f"OK inserted row {i}"
        if low.startswith("select"):
            # select cols from table [join table2 on a=b] [where ...] [order by col] [limit n]
            sel = cmd[6:cmd.lower().find("from")].strip()
            cols = [c.strip() for c in sel.split(",")] if sel != "*" else None
            rest = cmd[cmd.lower().find("from")+4:].strip()
            # join?
            if ' join ' in rest.lower():
                # select * from users join orders on users.id=orders.user_id
                m = rest
                jl = m.lower().find(' join ')
                left = m[:jl].strip().split()[0]
                after = m[jl+6:].strip()
                onl = after.lower().find(' on ')
                right = after[:onl].strip().split()[0]
                rem = after[onl+4:].strip()
                # on clause
                # parse on and remaining where/order/limit
                # split rem by where/order/limit
                on_expr = rem
                tail = ''
                for kw in (' where ',' order by ',' limit '):
                    pos = rem.lower().find(kw)
                    if pos != -1:
                        on_expr = rem[:pos].strip(); tail = rem[pos:].strip(); break
                lcol,rcol = on_expr.split('='); lcol=lcol.strip().split('.')[-1]; rcol=rcol.strip().split('.')[-1]
                # build joined rows
                joined=[]
                for lr in self.tables[left].rows:
                    for rr in self.tables[right].rows:
                        if lr.get(lcol)==rr.get(rcol):
                            merged = {f"{left}.{k}":v for k,v in lr.items()}
                            merged.update({f"{right}.{k}":v for k,v in rr.items()})
                            merged.update(lr); merged.update(rr)
                            joined.append(merged)
                # apply tail
                where=None; order_by=None; limit=None
                lowtail = tail.lower()
                if 'where ' in lowtail:
                    wstart = lowtail.find('where ')+6
                    wend = len(tail)
                    for kw in (' order by ',' limit '):
                        p=lowtail.find(kw)
                        if p!=-1 and p < wend and p>wstart: wend=p
                    where = tail[wstart:wend].strip()
                if 'order by ' in lowtail:
                    ostart=lowtail.find('order by ')+9
                    oend=len(tail)
                    p=lowtail.find(' limit ')
                    if p!=-1 and p>ostart: oend=p
                    order_by=tail[ostart:oend].strip()
                if 'limit ' in lowtail:
                    limit=int(tail[lowtail.find('limit ')+6:].strip())
                conds=parse_where(where) if where else None
                res=[]
                for r in joined:
                    if match_conds(r,conds):
                        res.append(r if cols is None or cols==['*'] else {c:r.get(c) for c in cols})
                if order_by:
                    desc=order_by.startswith('-'); key=order_by.lstrip('-')
                    res.sort(key=lambda r:(r.get(key) is None, r.get(key)), reverse=desc)
                if limit is not None: res=res[:limit]
                return res
            parts = rest.split()
            name = parts[0]
            where=None; order_by=None; limit=None
            lowrest = rest.lower()
            if 'where ' in lowrest:
                wstart = lowrest.find('where ')+6
                wend = len(rest)
                for kw in (' order by ',' limit '):
                    p=lowrest.find(kw)
                    if p!=-1 and p < wend and p>wstart: wend=p
                where = rest[wstart:wend].strip()
            if 'order by ' in lowrest:
                ostart=lowrest.find('order by ')+9
                oend=len(rest)
                p=lowrest.find(' limit ')
                if p!=-1 and p>ostart: oend=p
                order_by=rest[ostart:oend].strip()
            if 'limit ' in lowrest:
                limit=int(rest[lowrest.find('limit ')+6:].strip())
            return self.tables[name].select(where, cols, order_by, limit)
        if low.startswith("update "):
            # update users set age=31 where name='Alice'
            name = cmd.split()[1]
            set_part = cmd[cmd.lower().find(' set ')+5:]
            where=None
            if ' where ' in set_part.lower():
                wi = set_part.lower().find(' where ')
                where = set_part[wi+7:].strip()
                set_part = set_part[:wi]
            patch={}
            for a in set_part.split(','):
                k,v=a.split('=',1); patch[k.strip()]=parse_value(v)
            n=self.tables[name].update(where, patch)
            return f"OK updated {n}"
        if low.startswith("delete from"):
            name = cmd.split()[2]
            where = cmd[cmd.lower().find("where")+5:].strip() if 'where' in low else ''
            n=self.tables[name].delete(where)
            return f"OK deleted {n}"
        if low.startswith("create index"):
            # create index on users(age)
            m=cmd[cmd.find('on ')+3:]
            name=m[:m.find('(')].strip()
            col=m[m.find('(')+1:m.find(')')].strip()
            self.tables[name].create_index(col); return f"OK index {name}.{col}"
        raise ValueError(f"Unsupported: {cmd}")
    def save(self, path=None):
        path = path or self.path
        data = {name: {"columns": t.columns, "rows": t.rows, "primary_key": t.primary_key, "indexes": list(t.indexes.keys())} for name,t in self.tables.items()}
        with open(path, "w") as f: json.dump(data, f, indent=2)
    def load(self, path):
        data = json.load(open(path))
        for name, td in data.items():
            t = self.create_table(name, td["columns"], primary_key=td.get("primary_key"))
            for r in td["rows"]: t.rows.append(r)  # bypass pk check on load
            for col in td.get("indexes",[]): t.create_index(col)

if __name__ == "__main__":
    db = Database()
    print(db.execute("create table users (id primary key,name,age)"))
    print(db.execute("insert into users (id,name,age) values (1,'Alice',30)"))
    print(db.execute("insert into users (id,name,age) values (2,'Bob',25)"))
    print(db.execute("insert into users (id,name,age) values (3,'Cara',30)"))
    try:
        print(db.execute("insert into users (id,name,age) values (1,'Dupe',99)"))
    except Exception as e:
        print("pk error:", e)
    print(db.execute("create index on users(age)"))
    print("age=30:", db.execute("select * from users where age=30"))
    print("age>26:", db.execute("select name,age from users where age>26 order by -age"))
    print("limit 1:", db.execute("select * from users order by age limit 1"))
    print(db.execute("update users set age=31 where name='Alice'"))
    print("after update:", db.execute("select * from users where name='Alice'"))
    print(db.execute("delete from users where name='Bob'"))
    print("after delete:", db.execute("select * from users order by id"))
    # join demo
    db.execute("create table orders (oid,user_id,total)")
    db.execute("insert into orders (oid,user_id,total) values (10,1,99)")
    db.execute("insert into orders (oid,user_id,total) values (11,3,42)")
    print("join:", db.execute("select name,total from users join orders on id=user_id order by total"))
    db.save("/tmp/opencode/toydb.json")
    db2 = Database("/tmp/opencode/toydb.json")
    print("reloaded:", db2.execute("select * from users order by id"))
    print("DB demo OK.")
